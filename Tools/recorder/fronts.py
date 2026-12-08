"""Front coverage: how much of each country's front line has a division standing on it, day by day. Reads one of our
recordings or a hoi4-recorder one (HOI4's daily division snapshots), so the two games are measured alike.

    python fronts.py [REC] [--tags GER,SOV,...] [--year 1941] [--days]

A country's front provinces on a day are the land provinces it controls that border a land province controlled by a
country it is at war with (impassable provinces left out). A front province is covered when a division stands in it
whose country is at war with one of the enemies across that border (the country itself or an ally in the same war).

Per country, by year: front provinces (mean), coverage (covered / front), what its divisions could cover (one a
province, all of them: the coverage a country short of divisions can't pass), its divisions and the share of them
standing on its front; and two signs of trouble:
  gaps      front provinces left empty 7 days or more in a row (each counted once per stretch)
  dips      the coverage falling by 40 points or more within 14 days while the front stayed (the army left the
            line: a fallback, a regroup) and whether it came back within 30 days ("back")
With --days, each day's front and coverage for the countries named (the shape of a dip).

Our recordings: control from states.tsv's first day and control.tsv's province changes; divisions from divisions.tsv.
HOI4's: control.tsv (every province on the first day, then changes), divisions from unit_snapshots.tsv (only the
days it took a snapshot: at speed 5 it skips some). Both: who is at war from world.tsv. Adjacency from Hoi4Data's
provinces.png (both games use HOI4's province ids).
"""
import argparse
import csv
import json
import os
import re
import sys
from collections import Counter, defaultdict

HERE = os.path.dirname(os.path.abspath(__file__))
PROJECT = os.path.dirname(os.path.dirname(HERE))
OURS_ROOT = os.path.join(PROJECT, "Recordings")
HOI4_ROOT = r"D:\Stuff\Coding\hoi4\hoi4-recorder\recordings"
MAP = os.path.join(PROJECT, "Hoi4Data", "map")
MAJORS = ["GER", "ITA", "JAP", "SOV", "ENG", "FRA", "USA", "CHI"]
GAP_DAYS, DIP_POINTS, DIP_WINDOW, BACK_DAYS = 7, 0.40, 14, 30
MIN_FRONT = 3                       # fronts shorter than this are not judged


def day_of(text):
    m = re.match(r"(\d{4})[-.](\d{1,2})[-.](\d{1,2})", text or "")
    return f"{m.group(1)}-{int(m.group(2)):02d}-{int(m.group(3)):02d}" if m else None


def tsv(path, last_run=True):
    """Rows as dicts, the last run only (dates going back: the game started over in the same folder; LAST_RUN
    false: all of them)."""
    if not os.path.exists(path):
        return []
    csv.field_size_limit(10 ** 9)
    with open(path, encoding="utf-8", newline="") as f:
        r = csv.reader(f, delimiter="\t", quoting=csv.QUOTE_NONE)
        head = next(r, None) or []
        out = [dict(zip(head, p)) for p in r if len(p) == len(head)]
    if not last_run:
        return out
    start, last = 0, None
    for i, row in enumerate(out):
        d = day_of(row.get("date"))
        if d and last and d < last:
            start = i
        last = d or last
    return out[start:]


# --- the map: adjacency and impassable provinces, cached next to this file's recordings ---------------------------

def load_map():
    cache = os.path.join(OURS_ROOT, "benchmark", "adjacency.json")
    png = os.path.join(MAP, "provinces.png")
    if os.path.exists(cache) and os.path.getmtime(cache) >= os.path.getmtime(png):
        with open(cache, encoding="utf-8") as f:
            data = json.load(f)
        adj = {int(k): set(v) for k, v in data["adj"].items()}
        return adj, set(data["blocked"])
    import numpy as np
    from PIL import Image
    colour = {}
    with open(os.path.join(MAP, "definition.csv"), encoding="utf-8", errors="replace") as f:
        for line in f:
            p = line.split(";")
            if len(p) > 3 and p[0].isdigit():
                colour[(int(p[1]) << 16) | (int(p[2]) << 8) | int(p[3])] = int(p[0])
    img = np.asarray(Image.open(png).convert("RGB")).astype(np.uint32)
    packed = (img[:, :, 0] << 16) | (img[:, :, 1] << 8) | img[:, :, 2]
    keys, inv = np.unique(packed, return_inverse=True)
    ids = np.array([colour.get(int(k), 0) for k in keys], dtype=np.int32)[inv].reshape(packed.shape)
    adj = defaultdict(set)
    for a, b in ((ids[:, :-1], ids[:, 1:]), (ids[:-1, :], ids[1:, :]), (ids[:, -1], ids[:, 0])):  # the map wraps east-west
        m = a != b
        pairs = np.unique(np.stack([a[m], b[m]], axis=1), axis=0)
        for p, q in pairs.tolist():
            if p and q:
                adj[p].add(q)
                adj[q].add(p)
    # impassable: the impassable states' provinces and the water provinces; and the borders HOI4 closes
    text = open(os.path.join(MAP, "hoi4_regions.json5"), encoding="utf-8").read()
    def id_list(key):
        m = re.search(key + r":\s*\[([^\]]*)\]", text)
        return [int(x) for x in re.findall(r"\d+", m.group(1))] if m else []
    states = {int(k): [int(x) for x in re.findall(r"\d+", v)]
              for k, v in re.findall(r'"(\d+)":\s*\[([^\]]*)\]', text.split("strategic_regions")[0])}
    blocked = set(id_list("water_provinces"))
    for s in id_list("impassable_states"):
        blocked.update(states.get(s, []))
    path = os.path.join(MAP, "hoi4_impassable_borders.csv")
    if os.path.exists(path):
        with open(path, encoding="utf-8") as f:
            for row in csv.DictReader(f, delimiter=";"):
                a, b = int(row["impassable"]), int(row["neighbour"])
                adj[a].discard(b)
                adj[b].discard(a)
    os.makedirs(os.path.dirname(cache), exist_ok=True)
    with open(cache, "w", encoding="utf-8") as f:
        json.dump({"adj": {k: sorted(v) for k, v in adj.items()}, "blocked": sorted(blocked)}, f)
    return dict(adj), blocked


def state_provinces():
    text = open(os.path.join(MAP, "hoi4_regions.json5"), encoding="utf-8").read().split("strategic_regions")[0]
    return {int(k): [int(x) for x in re.findall(r"\d+", v)] for k, v in re.findall(r'"(\d+)":\s*\[([^\]]*)\]', text)}


# --- one recording as a stream of days: (day, control {prov: tag}, divisions {prov: {tag}}, enemies {tag: {tag}}) --

def find(name):
    for root in ("", OURS_ROOT, HOI4_ROOT):
        p = os.path.join(root, name) if root else name
        if p and os.path.isdir(p):
            return p
    raise SystemExit(f"no recording {name}")


def newest_ours():
    runs = sorted(d for d in os.listdir(OURS_ROOT) if re.match(r"\d{8}_\d{6}_", d))
    return os.path.join(OURS_ROOT, runs[-1])


def enemies_by_day(path):
    out = defaultdict(dict)
    for r in tsv(os.path.join(path, "world.tsv")):
        d = day_of(r.get("date"))
        e = (r.get("enemies") or "").replace(",", " ").split()
        if d and e:
            out[d][r["tag"]] = set(e)
    return out


def days_ours(path):
    control = {}
    sp = state_provinces()
    states = tsv(os.path.join(path, "states.tsv"))
    first = day_of(states[0]["date"]) if states else None
    for r in states:
        if day_of(r["date"]) != first:
            break
        for p in sp.get(int(r["state"]), []):
            control[p] = r["controller"]
    changes = defaultdict(list)
    for r in tsv(os.path.join(path, "control.tsv")):
        changes[day_of(r["date"])].append((int(r["province"]), r["to"]))
    moves = defaultdict(list)
    for r in tsv(os.path.join(path, "divisions.tsv")):
        moves[day_of(r["date"])].append((r["id"], r.get("tag", ""), int(r["province"] or 0), r["why"] == "gone"))
    enemies = enemies_by_day(path)
    where = {}                                   # division -> (province, tag)
    for d in sorted(set(changes) | set(moves) | set(enemies)):
        for p, tag in changes.get(d, []):
            control[p] = tag
        for i, tag, p, gone in moves.get(d, []):
            if gone:
                where.pop(i, None)
            else:
                where[i] = (p, tag)
        if d in enemies:
            divs = defaultdict(Counter)
            for p, tag in where.values():
                divs[p][tag] += 1
            yield d, control, divs, enemies[d]


def days_hoi4(path):
    # every province on the file's first day; a session started over writes only what differs from the last
    # map it wrote, so the base is the file's first day, then the last run's rows
    every = tsv(os.path.join(path, "control.tsv"), last_run=False)
    first = day_of(every[0]["date"]) if every else None
    control = {int(r["province"]): r["controller"] for r in every if day_of(r["date"]) == first}
    changes = defaultdict(list)
    for r in tsv(os.path.join(path, "control.tsv")):
        changes[day_of(r["date"])].append((int(r["province"]), r["controller"]))
    enemies = enemies_by_day(path)
    snaps = os.path.join(path, "unit_snapshots.tsv")

    def snapshots():
        cur, day, cols = defaultdict(Counter), None, None
        with open(snaps, encoding="utf-8", errors="replace") as f:
            for line in f:
                p = line.rstrip("\n").split("\t")
                if p[0] == "#snap":
                    d = day_of(p[1])
                    if d != day:
                        if day:
                            yield day, cur
                        cur, day = defaultdict(Counter), d
                    cols = [c for c in p[3:] if not c.startswith("class=")]
                    continue
                if cols is None or len(p) < len(cols) + 1:
                    continue
                row = dict(zip(cols, p[1:]))
                try:
                    if int(row["i30"]) == 0 and max(int(row[k]) for k in ("i20", "i28", "i78")) == 0:
                        continue                 # at sea or still deploying
                    cur[int(row["i1e0.a4"])][row["c1c8"]] += 1
                except (KeyError, ValueError):
                    continue
        if day:
            yield day, cur

    applied = set()
    change_days = sorted(changes)
    ci = 0
    for d, divs in snapshots():
        while ci < len(change_days) and change_days[ci] <= d:
            for p, tag in changes[change_days[ci]]:
                control[p] = tag
            ci += 1
        e = enemies.get(d)
        if e is None:                            # world.tsv skips days: the nearest earlier one
            earlier = [x for x in enemies if x <= d]
            e = enemies[max(earlier)] if earlier else {}
        yield d, control, divs, e


# --- the measure ----------------------------------------------------------------------------------------------------

def measure(path, tags=None):
    """{tag: {day: (front provinces, covered, {empty front provinces}, divisions, divisions on the front)}} for
    countries at war with a front (divisions: the country's own, wherever they are)."""
    adj, blocked = load_map()
    hoi4 = os.path.exists(os.path.join(path, "unit_snapshots.tsv"))
    out = defaultdict(dict)
    for d, control, divs, enemies in (days_hoi4(path) if hoi4 else days_ours(path)):
        fronts = defaultdict(dict)               # tag -> {province: {enemy tags across}}
        army = Counter()
        for c in divs.values():
            army.update(c)
        for p, tag in control.items():
            foes = enemies.get(tag)
            if not foes or p in blocked or (tags and tag not in tags):
                continue
            across = {control.get(q) for q in adj.get(p, ()) if q not in blocked} & foes
            if across:
                fronts[tag][p] = across
        for tag, provs in fronts.items():
            covered, empty, on_front = 0, set(), 0
            for p, across in provs.items():
                on_front += divs.get(p, {}).get(tag, 0)
                ok = any(x == tag or (enemies.get(x, set()) & across) for x in divs.get(p, ()))
                if ok:
                    covered += 1
                else:
                    empty.add(p)
            out[tag][d] = (len(provs), covered, empty, army[tag], on_front)
    return out


def judge(series):
    """Gaps (empty stretches of GAP_DAYS or more) and dips with whether they came back. SERIES: {day: (n, c, empty)}."""
    import datetime
    days = sorted(series)
    date = {d: datetime.date.fromisoformat(d) for d in days}
    gaps, open_since = [], {}
    for d in days:
        n, c, empty = series[d][:3]
        for p in list(open_since):
            if p not in empty:
                start = open_since.pop(p)
                if (date[d] - date[start]).days >= GAP_DAYS:
                    gaps.append((start, d, p))
        for p in empty:
            open_since.setdefault(p, d)
    for p, start in open_since.items():
        if (date[days[-1]] - date[start]).days >= GAP_DAYS:
            gaps.append((start, days[-1], p))
    dips = []
    share = {d: series[d][1] / series[d][0] for d in days if series[d][0] >= MIN_FRONT}
    sd = sorted(share)
    i = 0
    while i < len(sd):
        d = sd[i]
        # the highest share in the DIP_WINDOW days before
        before = [share[x] for x in sd[max(0, i - 60):i] if 0 < (date[d] - date[x]).days <= DIP_WINDOW]
        if before and max(before) - share[d] >= DIP_POINTS:
            top = max(before)
            back = next((x for x in sd[i + 1:] if (date[x] - date[d]).days <= BACK_DAYS and share[x] >= top - DIP_POINTS / 2), None)
            dips.append((d, top, share[d], back))
            j = i + 1                            # one dip per fall: skip to where it is no longer low
            while j < len(sd) and share[sd[j]] < top - DIP_POINTS / 2 and (date[sd[j]] - date[d]).days <= BACK_DAYS:
                j += 1
            i = j
            continue
        i += 1
    return gaps, dips


def main():
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("rec", nargs="?")
    ap.add_argument("--tags", default=",".join(MAJORS))
    ap.add_argument("--year")
    ap.add_argument("--days", action="store_true", help="each day's front and coverage for the countries named")
    a = ap.parse_args()
    path = find(a.rec) if a.rec else newest_ours()
    tags = [t for t in a.tags.split(",") if t] if a.tags != "all" else None
    data = measure(path, set(tags) if tags else None)
    print(f"# {path}\nfront coverage: share of front provinces with a division on them (fronts of {MIN_FRONT}+ provinces)\n")
    for tag in sorted(data, key=lambda t: (tags.index(t) if tags and t in tags else 99, t)):
        series = {d: v for d, v in data[tag].items() if not a.year or d.startswith(a.year)}
        series = {d: v for d, v in series.items() if v[0] >= MIN_FRONT}
        if not series:
            continue
        gaps, dips = judge(series)
        by = defaultdict(list)
        for d, (n, c, _, army, on) in series.items():
            by[d[:4]].append((n, c, army, on))
        print(tag)
        for y, v in sorted(by.items()):
            n = sum(x[0] for x in v)
            print(f"     {y}: front {n / len(v):4.0f} provs, covered {sum(x[1] for x in v) / n:4.0%}"
                  f" (its divisions could cover {sum(min(x[0], x[2]) for x in v) / n:4.0%}),"
                  f" divisions {sum(x[2] for x in v) / len(v):5.0f}, on the front {sum(x[3] for x in v) / max(1, sum(x[2] for x in v)):4.0%}")
        print(f"     gaps {len(gaps)} (empty {GAP_DAYS}+ days), dips {len(dips)}, came back {sum(1 for x in dips if x[3])}")
        for d, top, low, back in dips[:8]:
            print(f"     dip {d}: {top:.0%} -> {low:.0%}" + (f", back {back}" if back else ", not back in 30 days"))
        if a.days:
            for d in sorted(series):
                n, c, _, army, on = series[d]
                print(f"     {d} front {n:4} covered {c:4} {c / n:5.0%}  divisions {army:4} on the front {on:4}")


if __name__ == "__main__":
    main()
