"""Set one of our observer runs against a real HOI4 observer game of the same years: a rough benchmark, not a 1:1 test.

    python Tools/benchmark/compare.py HOI4_REC OUR_REC [--out FILE.html] [--majors GER,ITA,...]

HOI4_REC is a hoi4-recorder recording (a name under D:/Stuff/Coding/hoi4/hoi4-recorder/recordings, or a path) made by
its cmdrec.py; OUR_REC is one of ours (a name under Recordings/, or a path; default the newest). Writes a self-contained
HTML report (default Recordings/benchmark/<HOI4>_vs_<ours>.html) with:

  Speed        real time per game day (HOI4: bridge.bench tick_bench_*.tsv wall/tick ms; ours: perf.tsv frame time and
               sim_ms), by month and by year. Ours runs in the editor and both run with their recorder on.
  Wars         every war of the majors (world.tsv enemies): start and end in each game, side by side
  Countries    countries that stop existing (annexed or capitulated away) and new ones (released, civil wars)
  Governments  ruling ideology changes; faction membership at the end
  Majors       factories (civilian, military, naval), divisions, manpower pool and controlled states over time
  Territory    state counts held by each major at milestone dates, and the world map (state controllers) at each
  Battles      land battles going on each day
  Fronts       how much of each major's front has a division on it (Tools/recorder/fronts.py)
  Activity     the share of divisions in battle, moving or idle each day (HOI4: unit_snapshots.tsv and
               battle_divisions.tsv; ours: divisions.tsv and battles.tsv)

Both recorders write world.tsv (every country daily) and states.tsv (state owner/controller changes) in the same
columns; the HOI4 one from 2026-12-08 on. A section whose files a recording lacks says so and is skipped.
"""
import argparse
import base64
import csv
import glob
import io
import os
import re
import sys
from collections import defaultdict

HERE = os.path.dirname(os.path.abspath(__file__))
PROJECT = os.path.dirname(os.path.dirname(HERE))
OURS_ROOT = os.path.join(PROJECT, "Recordings")
HOI4_ROOT = r"D:\Stuff\Coding\hoi4\hoi4-recorder\recordings"
DATA = os.path.join(PROJECT, "Hoi4Data")
MAJORS = ["GER", "ITA", "JAP", "SOV", "ENG", "FRA", "USA", "CHI"]
MILESTONES = ["1936-01-01", "1937-01-01", "1938-01-01", "1939-01-01", "1939-10-01", "1940-07-01", "1941-01-01",
              "1942-01-01", "1943-01-01", "1944-01-01", "1945-01-01"]
IDEOLOGY = {"fascist": "fascism", "fascism": "fascism", "communist": "communism", "communism": "communism",
            "democratic": "democratic", "non-aligned": "neutrality", "neutrality": "neutrality"}
EUROPE = (2350, 150, 3750, 1000)     # x0, y0, x1, y1 on provinces.png: Europe, North Africa and the Middle East

csv.field_size_limit(1 << 30)


# --- reading ---------------------------------------------------------------------------------------------------------

def find(root, name):
    if name and os.path.isdir(name):
        return os.path.abspath(name)
    if name:
        p = os.path.join(root, name)
        if os.path.isdir(p):
            return p
        sys.exit(f"no recording {name} in {root}")
    dirs = sorted(d for d in glob.glob(os.path.join(root, "*")) if os.path.isdir(d) and os.path.exists(os.path.join(d, "meta.json")))
    if not dirs:
        sys.exit(f"no recordings in {root}")
    return dirs[-1]


def rows(path, last_run=True):
    """The TSV's rows as dicts; [] when missing. A row cut off by a stopped session is dropped. When the dates go back
    (the game started over from an earlier date into the same folder), only the rows from the last start are kept
    (LAST_RUN false: all of them)."""
    if not os.path.exists(path):
        return []
    with open(path, encoding="utf-8", newline="") as f:
        r = csv.reader(f, delimiter="\t", quoting=csv.QUOTE_NONE)
        head = next(r, None)
        if not head:
            return []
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


def day_of(text):
    """'1939-09-01', '1939-09-01 14', '1939.9.1' -> '1939-09-01'."""
    m = re.match(r"(\d{4})[-.](\d{1,2})[-.](\d{1,2})", text or "")
    return f"{m.group(1)}-{int(m.group(2)):02d}-{int(m.group(3)):02d}" if m else None


def num(v):
    try:
        return float(v)
    except (TypeError, ValueError):
        return 0.0


def days_between(a, b):
    import datetime
    return (datetime.date.fromisoformat(b) - datetime.date.fromisoformat(a)).days


class Run:
    """One recording read into the same shape, whichever game made it."""

    def __init__(self, path, game):
        self.path, self.game = path, game
        self.name = os.path.basename(path.rstrip("\\/"))
        self.world = defaultdict(dict)          # day -> tag -> row
        for r in rows(os.path.join(path, "world.tsv")):
            d = day_of(r.get("date"))
            if d:
                self.world[d][r["tag"]] = r
        self.days = sorted(self.world)
        # (day, state, owner, controller), in order. Only changes are written, and a recorder restarted on a game that
        # started over carries on from the map it last wrote: so the file's first day (every state) comes first, then
        # the last run's rows, which hold every state that differed from what was written before.
        every = rows(os.path.join(path, "states.tsv"), last_run=False)
        last = rows(os.path.join(path, "states.tsv"))
        base = [r for r in every if r.get("date") == every[0].get("date")] if every and len(last) < len(every) else []
        self.states = []
        for r in base + last:
            d = day_of(r.get("date"))
            if d and r.get("state", "").isdigit():
                self.states.append((d, int(r["state"]), r.get("owner", ""), r.get("controller", "")))
        self.battles = defaultdict(set)         # day -> provinces with a land battle
        for r in rows(os.path.join(path, "battles.tsv")):
            d = day_of(r.get("date"))
            p = r.get("province") or r.get("to")
            if d and p:
                self.battles[d].add(p)
        self.speed = {}                         # day -> (wall ms, sim/tick ms)
        if game == "hoi4":
            last = None
            for f in sorted(glob.glob(os.path.join(path, "tick_bench*.tsv"))):     # one per session, by start time
                with open(f, encoding="utf-8") as h:
                    for line in h:
                        p = line.rstrip("\n").split("\t")
                        d = day_of(p[0]) if p and not p[0].startswith("#") else None
                        if d and len(p) >= 4:
                            if last and d < last:
                                self.speed.clear()          # the game started over: keep the last run's days only
                            self.speed[d] = (num(p[2]), num(p[3]))
                            last = d
        else:
            for r in rows(os.path.join(path, "perf.tsv")):
                d = day_of(r.get("date"))
                if d:
                    self.speed[d] = (num(r.get("frames")) * num(r.get("frame_ms_avg")), num(r.get("sim_ms")))
        all_days = self.days or sorted(self.battles) or sorted(self.speed)
        self.first = all_days[0] if all_days else None
        self.last = all_days[-1] if all_days else None

    def label(self):
        return "HOI4" if self.game == "hoi4" else "ours"

    def owners_at(self, day):
        """{state: (owner, controller)} as of DAY (the last row on or before it)."""
        out = {}
        for d, s, o, c in self.states:
            if d > day:
                break
            out[s] = (o, c)
        return out

    def wars(self):
        """{(a, b) sorted: [[start, end], ...]} from world.tsv's enemies. A war ends on the last recorded day the pair
        was at war before a recorded day they weren't: days the recorder missed don't break it."""
        out = defaultdict(list)
        open_ = set()
        for d in self.days:
            now = set()
            for tag, r in self.world[d].items():
                for e in (r.get("enemies") or "").split():
                    now.add(tuple(sorted((tag, e))))
            for pair in now:
                if pair in open_:
                    out[pair][-1][1] = d
                else:
                    out[pair].append([d, d])
            open_ = now
        return out

    def series(self, tag, col):
        return [(d, num(self.world[d][tag].get(col))) for d in self.days if tag in self.world[d]]

    def existed(self):
        """{tag: (first day, last day)} in world.tsv."""
        out = {}
        for d in self.days:
            for t in self.world[d]:
                out[t] = (out[t][0], d) if t in out else (d, d)
        return out


# --- charts ------------------------------------------------------------------------------------------------------------

def png(fig):
    import matplotlib.pyplot as plt
    b = io.BytesIO()
    fig.savefig(b, format="png", dpi=90, bbox_inches="tight")
    plt.close(fig)
    return f'<img src="data:image/png;base64,{base64.b64encode(b.getvalue()).decode()}">'


def dates(ds):
    import datetime
    return [datetime.date.fromisoformat(d) for d in ds]


HOI4_COLOUR, OURS_COLOUR = "#2a6fb0", "#d9662b"


def small_multiples(hoi4, ours, majors, col, title, scale=1.0):
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.pyplot as plt
    cols = 4
    rows_ = (len(majors) + cols - 1) // cols
    fig, axes = plt.subplots(rows_, cols, figsize=(14, 2.6 * rows_), sharex=True, squeeze=False)
    for i, tag in enumerate(majors):
        ax = axes[i // cols][i % cols]
        for run, colour in ((hoi4, HOI4_COLOUR), (ours, OURS_COLOUR)):
            s = run.series(tag, col)
            if s:
                ax.plot(dates([d for d, _ in s]), [v * scale for _, v in s], color=colour, lw=1.4, label=run.label())
        ax.set_title(tag, fontsize=10)
        ax.grid(alpha=0.3)
        ax.tick_params(labelsize=8)
    for j in range(len(majors), rows_ * cols):
        axes[j // cols][j % cols].axis("off")
    axes[0][0].legend(fontsize=8)
    fig.suptitle(title, fontsize=12)
    fig.tight_layout()
    return png(fig)


def monthly(d2v):
    """{day: value} -> ([month start], [mean])."""
    by = defaultdict(list)
    for d, v in d2v.items():
        by[d[:7]].append(v)
    ms = sorted(by)
    return [m + "-01" for m in ms], [sum(by[m]) / len(by[m]) for m in ms]


def line_chart(series, title, ylabel, log=False):
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.pyplot as plt
    fig, ax = plt.subplots(figsize=(14, 3.4))
    for label, (xs, ys), colour in series:
        if xs:
            ax.plot(dates(xs), ys, color=colour, lw=1.5, label=label)
    if log:
        ax.set_yscale("log")
    ax.set_title(title, fontsize=12)
    ax.set_ylabel(ylabel)
    ax.grid(alpha=0.3)
    ax.legend(fontsize=9)
    fig.tight_layout()
    return png(fig)


# --- map ----------------------------------------------------------------------------------------------------------------

class WorldMap:
    """The province map (a part of it, at 1/SCALE of its size), each pixel's state, so a {state: tag} colours it."""

    def __init__(self, scale=4, box=None):
        import numpy as np
        from PIL import Image
        self.np = np
        im = Image.open(os.path.join(DATA, "map", "provinces.png")).convert("RGB")
        a = np.asarray(im)
        if box:                                                # (x0, y0, x1, y1) in full-size pixels
            a = a[box[1]:box[3], box[0]:box[2]]
        a = a[::scale, ::scale]
        packed = (a[..., 0].astype(np.int64) << 16) | (a[..., 1].astype(np.int64) << 8) | a[..., 2]
        colour_to_prov = {}
        with open(os.path.join(DATA, "map", "definition.csv"), encoding="utf-8", errors="replace") as f:
            for line in f:
                p = line.split(";")
                if len(p) >= 4 and p[0].isdigit():
                    colour_to_prov[(int(p[1]) << 16) | (int(p[2]) << 8) | int(p[3])] = int(p[0])
        text = open(os.path.join(DATA, "map", "hoi4_regions.json5"), encoding="utf-8").read()
        states = re.search(r"states:\s*\{(.*?)\n  \}", text, re.S).group(1)
        prov_state = {}
        for sid, provs in re.findall(r'"(\d+)":\s*\[([^\]]*)\]', states):
            for p in provs.split(","):
                if p.strip().isdigit():
                    prov_state[int(p)] = int(sid)
        keys, inverse = np.unique(packed, return_inverse=True)
        lut = np.array([prov_state.get(colour_to_prov.get(int(k), -1), 0) for k in keys], dtype=np.int32)
        self.state = lut[inverse].reshape(packed.shape)
        self.colours = {}
        for f in glob.glob(os.path.join(DATA, "common", "countries", "*.json5")):
            m = re.search(r"color:\s*\[(\d+),\s*(\d+),\s*(\d+)\]", open(f, encoding="utf-8").read())
            if m:
                self.colours[os.path.splitext(os.path.basename(f))[0]] = tuple(int(x) for x in m.groups())

    def colour(self, tag):
        if tag in self.colours:
            return self.colours[tag]
        h = sum(ord(c) * 31 ** i for i, c in enumerate(tag or "?"))
        return (80 + h % 150, 80 + (h // 150) % 150, 80 + (h // 22500) % 150)

    def render(self, holder):
        """holder: {state: tag} -> PNG <img>. Sea and unowned land stay plain."""
        np = self.np
        from PIL import Image
        n = int(self.state.max()) + 1
        lut = np.zeros((n, 3), dtype=np.uint8)
        lut[:] = (60, 80, 110)                                 # sea
        for s, tag in holder.items():
            if 0 < s < n and tag:
                lut[s] = self.colour(tag)
        img = lut[self.state]
        edge = np.zeros(self.state.shape, dtype=bool)          # state borders, darker
        edge[:, 1:] |= self.state[:, 1:] != self.state[:, :-1]
        edge[1:, :] |= self.state[1:, :] != self.state[:-1, :]
        img = img.copy()
        img[edge & (self.state > 0)] = (img[edge & (self.state > 0)] * 0.6).astype(np.uint8)
        b = io.BytesIO()
        Image.fromarray(img).save(b, format="PNG", optimize=True)
        return f'<img class="map" src="data:image/png;base64,{base64.b64encode(b.getvalue()).decode()}">'


# --- report ---------------------------------------------------------------------------------------------------------------

def esc(s):
    return str(s).replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")


def table(head, body):
    h = "".join(f"<th>{esc(x)}</th>" for x in head)
    b = "".join("<tr>" + "".join(f"<td>{x}</td>" for x in r) + "</tr>" for r in body)
    return f"<table><tr>{h}</tr>{b}</table>"


def span_text(spans):
    return "<br>".join(f"{a} &rarr; {b}" for a, b in spans) if spans else '<span class="none">none</span>'


def speed_section(hoi4, ours):
    out = ["<h2>Speed</h2>"]
    if not hoi4.speed and not ours.speed:
        return out + ["<p>No timing in either recording (HOI4: tick_bench*.tsv from cmdrec; ours: perf.tsv).</p>"]
    out.append("<p>Real time each game day took. HOI4: <code>bridge.bench</code> (wall = first tick of a day to the next "
               "day's, tick = time inside the hourly ticks). Ours: the frame times of the day summed (wall) and the "
               "simulation's own milliseconds (<code>sim_ms</code>). Both with their recorder running; ours in the Unity "
               "editor, so a build would be faster. Days longer than 10 s (paused, or a window in the background) are left out.</p>")
    series = []
    for run, colour in ((hoi4, HOI4_COLOUR), (ours, OURS_COLOUR)):
        wall = {d: w / 1000 for d, (w, _) in run.speed.items() if 0 < w < 10000}
        tick = {d: t for d, (w, t) in run.speed.items() if 0 < w < 10000}
        series.append((f"{run.label()} wall s/day", monthly(wall), colour))
        run._wall, run._tick = wall, tick
    out.append(line_chart(series, "Real seconds per game day (monthly mean)", "s / day"))
    out.append(line_chart([(f"{r.label()} simulation ms/day", monthly(r._tick), c)
                           for r, c in ((hoi4, HOI4_COLOUR), (ours, OURS_COLOUR))],
                          "Simulation (tick) milliseconds per game day (monthly mean)", "ms / day"))
    years = sorted({d[:4] for d in list(hoi4._wall) + list(ours._wall)})
    body = []
    for y in years:
        row = [y]
        for run in (hoi4, ours):
            w = [v for d, v in run._wall.items() if d.startswith(y)]
            t = [v for d, v in run._tick.items() if d.startswith(y)]
            row += [f"{len(w)}", f"{sum(w) / 60:.1f}" if w else "", f"{sum(w) / len(w):.2f}" if w else "",
                    f"{sum(t) / len(t):.0f}" if t else ""]
        body.append(row)
    tot = ["all"]
    for run in (hoi4, ours):
        w, t = list(run._wall.values()), list(run._tick.values())
        tot += [f"{len(w)}", f"{sum(w) / 60:.1f}" if w else "", f"{sum(w) / len(w):.2f}" if w else "",
                f"{sum(t) / len(t):.0f}" if t else ""]
    body.append(tot)
    out.append(table(["year", "HOI4 days", "HOI4 minutes", "HOI4 s/day", "HOI4 tick ms/day",
                      "ours days", "ours minutes", "ours s/day", "ours sim ms/day"], body))
    return out


def wars_section(hoi4, ours, majors):
    out = ["<h2>Wars</h2>"]
    if not hoi4.days or not ours.days:
        return out + [f"<p>Needs world.tsv in both (HOI4: {'yes' if hoi4.days else 'no'}, ours: {'yes' if ours.days else 'no'}).</p>"]
    wh, wo = hoi4.wars(), ours.wars()
    out.append("<p>From each country's enemies on the recorded days (HOI4's recorder gets one every 1-5 days, ours every "
               "day); a pair at peace on a recorded day and at war again later counts as a new war. Major against major "
               "first, then each major's other enemies.</p>")
    body = []
    for i, a in enumerate(majors):
        for b in majors[i + 1:]:
            pair = tuple(sorted((a, b)))
            if wh.get(pair) or wo.get(pair):
                body.append([f"{a} &ndash; {b}", span_text(wh.get(pair)), span_text(wo.get(pair))])
    out.append("<h3>Majors against majors</h3>")
    out.append(table(["pair", "HOI4", "ours"], body) if body else "<p>No major fought another in either game.</p>")
    out.append("<h3>Each major's other enemies (first war's start)</h3>")
    body = []
    for a in majors:
        others = set()
        for pair in list(wh) + list(wo):
            if a in pair:
                b = pair[0] if pair[1] == a else pair[1]
                if b not in majors:
                    others.add(b)
        if not others:
            continue
        def first(w, b):
            s = w.get(tuple(sorted((a, b))))
            return s[0][0] if s else ""
        cells = sorted(others, key=lambda b: min(x for x in (first(wh, b), first(wo, b)) if x))
        h = ", ".join(f"{b} {first(wh, b)}" for b in cells if first(wh, b))
        o = ", ".join(f"{b} {first(wo, b)}" for b in cells if first(wo, b))
        body.append([a, h or '<span class="none">none</span>', o or '<span class="none">none</span>'])
    out.append(table(["major", "HOI4", "ours"], body))
    return out


def countries_section(hoi4, ours):
    out = ["<h2>Countries</h2>"]
    if not hoi4.days or not ours.days:
        return out + ["<p>Needs world.tsv in both.</p>"]
    eh, eo = hoi4.existed(), ours.existed()
    gone = sorted({t for t, (_, l) in eh.items() if l < hoi4.last} | {t for t, (_, l) in eo.items() if l < ours.last})
    body = [[t, eh[t][1] if t in eh and eh[t][1] < hoi4.last else "", eo[t][1] if t in eo and eo[t][1] < ours.last else ""]
            for t in gone]
    out.append("<h3>Gone (last day the country existed)</h3>")
    out.append(table(["country", "HOI4", "ours"], sorted(body, key=lambda r: min(x for x in r[1:] if x))) if body else "<p>None.</p>")
    new = sorted({t for t, (f, _) in eh.items() if f > hoi4.first} | {t for t, (f, _) in eo.items() if f > ours.first})
    body = [[t, eh[t][0] if t in eh and eh[t][0] > hoi4.first else "", eo[t][0] if t in eo and eo[t][0] > ours.first else ""]
            for t in new]
    out.append("<h3>New (first day it existed: released, civil wars)</h3>")
    out.append(table(["country", "HOI4", "ours"], body) if body else "<p>None.</p>")
    return out


def governments_section(hoi4, ours, majors):
    out = ["<h2>Governments and factions</h2>"]
    if not hoi4.days or not ours.days:
        return out + ["<p>Needs world.tsv in both.</p>"]

    def changes(run):
        last, ch = {}, defaultdict(list)
        for d in run.days:
            for t, r in run.world[d].items():
                i = IDEOLOGY.get(r.get("ideology", ""), r.get("ideology", ""))
                if t in last and last[t] != i:
                    ch[t].append(f"{d} {last[t]} &rarr; {i}")
                last[t] = i
        return ch
    ch, co = changes(hoi4), changes(ours)
    body = [[t, "<br>".join(ch.get(t, [])), "<br>".join(co.get(t, []))] for t in sorted(set(ch) | set(co))]
    out.append("<h3>Ruling ideology changes</h3>")
    out.append(table(["country", "HOI4", "ours"], body) if body else "<p>None in either.</p>")

    def factions(run):
        f = defaultdict(list)
        for t, r in run.world[run.last].items():
            if r.get("faction"):
                f[r["faction"]].append(t)
        return f
    fh, fo = factions(hoi4), factions(ours)
    body = [[esc(n), " ".join(sorted(fh.get(n, []))), " ".join(sorted(fo.get(n, [])))] for n in sorted(set(fh) | set(fo))]
    out.append(f"<h3>Factions on the last day (HOI4 {hoi4.last}, ours {ours.last})</h3>")
    out.append(table(["faction", "HOI4", "ours"], body) if body else "<p>No factions.</p>")
    return out


def majors_section(hoi4, ours, majors):
    out = ["<h2>Majors</h2>"]
    if not hoi4.days or not ours.days:
        return out + ["<p>Needs world.tsv in both.</p>"]
    for col, title, scale in (("num_of_civilian_factories", "Civilian factories", 1),
                              ("num_of_military_factories", "Military factories", 1),
                              ("num_of_naval_factories", "Dockyards", 1),
                              ("num_divisions", "Divisions", 1),
                              ("manpower", "Manpower pool (thousands)", 0.001),
                              ("num_of_controlled_states", "Controlled states", 1)):
        out.append(small_multiples(hoi4, ours, majors, col, title, scale))
    return out


def territory_section(hoi4, ours, majors, draw_maps):
    out = ["<h2>Territory</h2>"]
    if not hoi4.states or not ours.states:
        return out + [f"<p>Needs states.tsv in both (HOI4: {'yes' if hoi4.states else 'no'}, ours: {'yes' if ours.states else 'no'}).</p>"]
    reach = min(hoi4.last or "", ours.last or "")
    ms = [m for m in MILESTONES if m <= reach] + ([reach] if reach and reach not in MILESTONES else [])
    body = []
    for m in ms:
        oh, oo = hoi4.owners_at(m), ours.owners_at(m)
        row = [m]
        for t in majors:
            h = sum(1 for _, c in oh.values() if c == t)
            o = sum(1 for _, c in oo.values() if c == t)
            row.append(f"{h} / {o}")
        body.append(row)
    out.append("<p>States each major controls (HOI4 / ours).</p>")
    out.append(table(["date"] + majors, body))
    if draw_maps:
        try:
            wm, eu = WorldMap(4), WorldMap(2, EUROPE)
        except Exception as e:      # noqa: BLE001  a missing map leaves the tables
            return out + [f"<p>No maps: {esc(e)}</p>"]
        out.append("<h3>Maps (state controllers)</h3>")
        for m in ms:
            oh, oo = hoi4.owners_at(m), ours.owners_at(m)
            hh, ho = {s: c for s, (_, c) in oh.items()}, {s: c for s, (_, c) in oo.items()}
            out.append(f'<h4>{m}</h4><div class="pair"><div><b>HOI4</b>{wm.render(hh)}</div><div><b>ours</b>{wm.render(ho)}</div></div>'
                       f'<div class="pair"><div>{eu.render(hh)}</div><div>{eu.render(ho)}</div></div>')
    return out


def battles_section(hoi4, ours):
    out = ["<h2>Battles</h2>"]
    if not hoi4.battles and not ours.battles:
        return out + ["<p>No battles.tsv in either.</p>"]
    out.append("<p>Provinces with a land battle going on, each day (monthly mean). HOI4 reads its combats once a day, "
               "ours every hour (counted once per province and day), so ours can count a short fight HOI4 missed.</p>")
    out.append(line_chart([(r.label(), monthly({d: len(v) for d, v in r.battles.items()}), c)
                           for r, c in ((hoi4, HOI4_COLOUR), (ours, OURS_COLOUR))],
                          "Land battles per day", "battles"))
    return out


def hoi4_activity(path):
    """HOI4: {day: (divisions, {fought}, {moved} or None)} from unit_snapshots.tsv (every division, most days) and
    battle_divisions.tsv. Moved = another province than the day before, so it is known (not None) only on days whose
    previous snapshot is the day before (the recorder skips days at speed 5). Divisions keyed (owner, id)."""
    snaps = os.path.join(path, "unit_snapshots.tsv")
    if not os.path.exists(snaps):
        return {}
    days = {}
    prev, prev_day, cur, day, cols = {}, None, {}, None, None

    def close():
        if day:  # moved only when the previous snapshot is the day before (None: not known)
            one = prev_day and days_between(prev_day, day) == 1
            days[day] = [len(cur), set(), {k for k, p in cur.items() if k in prev and prev[k] != p} if one else None]

    with open(snaps, encoding="utf-8", errors="replace") as f:
        for line in f:
            p = line.rstrip("\n").split("\t")
            if p[0] == "#snap":
                d = day_of(p[1])
                if d != day:
                    if day and d < day:              # the game started over: keep the last run
                        days.clear(); prev, prev_day, cur, day = {}, None, {}, None
                    if day:
                        close()
                        prev, prev_day = cur, day
                    cur, day = {}, d
                cols = [c for c in p[3:] if not c.startswith("class=")]
                continue
            if cols is None or len(p) < len(cols) + 1:
                continue
            row = dict(zip(cols, p[1:]))
            try:
                if int(row["i30"]) == 0 and max(int(row[k]) for k in ("i20", "i28", "i78")) == 0:
                    continue                         # at sea or still deploying
                cur[(row["c1c8"], p[0])] = int(row["i1e0.a4"])
            except (KeyError, ValueError):
                continue
    close()
    for r in rows(os.path.join(path, "battle_divisions.tsv")):
        d = day_of(r.get("date"))
        if d in days:
            days[d][1].add((r.get("owner"), r.get("division")))
    return {d: (n, f, m) for d, (n, f, m) in days.items()}


def our_activity(run):
    """Ours: {day: (divisions, {fought}, {moved})} from divisions.tsv (a row at every province change), battles.tsv
    (each hour's attackers and defenders) and world.tsv (divisions per country)."""
    moved, fought = defaultdict(set), defaultdict(set)
    last = {}
    for r in rows(os.path.join(run.path, "divisions.tsv")):
        d, i = day_of(r.get("date")), r.get("id")
        if not d or r.get("why") == "gone":
            continue
        if i in last and last[i] != r.get("province"):
            moved[d].add(i)
        last[i] = r.get("province")
    for r in rows(os.path.join(run.path, "battles.tsv")):
        d = day_of(r.get("date"))
        for side in ("attackers", "defenders"):
            fought[d].update(i for i in (r.get(side) or "").split(",") if i)
    out = {}
    for d in run.days:
        n = int(sum(num(r.get("num_divisions")) for r in run.world[d].values()))
        if n:
            out[d] = (n, fought.get(d, set()), moved.get(d, set()))
    return out


def fronts_section(hoi4, ours, majors):
    """Front coverage (Tools/recorder/fronts.py): how much of each major's front has a division on it."""
    out = ["<h2>Fronts</h2>"]
    sys.path.insert(0, os.path.join(PROJECT, "Tools", "recorder"))
    import fronts
    try:
        data = [(run, fronts.measure(run.path, set(majors))) for run in (hoi4, ours)]
    except (OSError, KeyError, ValueError) as e:
        return out + [f"<p>Not measured: {esc(str(e))}</p>"]
    out.append("<p>A country's front provinces are the land provinces it controls that border a province held by an enemy; "
               "a front province is covered when a division of the country or an ally in that war stands in it "
               "(<code>Tools/recorder/fronts.py</code>, which also lists each country's gaps and dips). <b>could</b>: the "
               "coverage its own divisions allow at one a province; <b>on front</b>: the share of its divisions standing on "
               f"its front. Fronts shorter than {fronts.MIN_FRONT} provinces are left out; HOI4 only on its snapshot days.</p>")
    years = sorted({d[:4] for _, m in data for s in m.values() for d in s})
    for tag in majors:
        if not any(tag in m for _, m in data):
            continue
        body = []
        for y in years:
            row = [y]
            for _, m in data:
                v = [x for d, x in m.get(tag, {}).items() if d.startswith(y) and x[0] >= fronts.MIN_FRONT]
                if not v:
                    row += ["", "", "", "", ""]
                    continue
                n = sum(x[0] for x in v)
                row += [f"{n / len(v):.0f}", f"{sum(x[1] for x in v) / n:.0%}", f"{sum(min(x[0], x[3]) for x in v) / n:.0%}",
                        f"{sum(x[3] for x in v) / len(v):.0f}", f"{sum(x[4] for x in v) / max(1, sum(x[3] for x in v)):.0%}"]
            if any(row[1:]):
                body.append(row)
        if body:
            out.append(f"<h4>{tag}</h4>")
            out.append(table(["year", "HOI4 front", "HOI4 covered", "HOI4 could", "HOI4 divisions", "HOI4 on front",
                              "ours front", "ours covered", "ours could", "ours divisions", "ours on front"], body))
    return out


def activity_section(hoi4, ours):
    out = ["<h2>Activity</h2>"]
    acts = [(hoi4, hoi4_activity(hoi4.path), HOI4_COLOUR), (ours, our_activity(ours), OURS_COLOUR)]
    if not acts[0][1] or not acts[1][1]:
        return out + ["<p>Needs HOI4's unit_snapshots.tsv and battle_divisions.tsv, and our divisions.tsv and battles.tsv.</p>"]
    out.append("<p>What the divisions do each day, as shares of all divisions: <b>in battle</b> (on either side of a land "
               "battle that day), <b>moved</b> (in another province than the day before, and not in battle), <b>idle</b> "
               "(neither). HOI4's recorder skips days at speed 5: in battle counts every recorded day, moved and idle "
               "only days whose previous snapshot is the day before (days: recorded (with movement known)). HOI4 leaves out divisions at sea or still deploying (no strength and no organisation).</p>")
    shares = {}
    for run, act, _ in acts:
        f = {d: len(fs) / n for d, (n, fs, ms) in act.items()}
        m = {d: len(ms - fs) / n for d, (n, fs, ms) in act.items() if ms is not None}
        shares[run.label()] = (f, m)
    out.append(line_chart([(f"{r.label()} in battle", monthly({d: v * 100 for d, v in shares[r.label()][0].items()}), c)
                           for r, _, c in acts]
                          + [(f"{r.label()} moved", monthly({d: v * 100 for d, v in shares[r.label()][1].items()}), c)
                             for r, _, c in acts],
                          "Divisions in battle and moving (% of all, monthly mean)", "%"))
    years = sorted({d[:4] for _, act, _ in acts for d in act})
    body = []
    for y in years:
        row = [y]
        for _, act, _ in acts:
            ds = [v for d, v in act.items() if d.startswith(y)]
            n = sum(v[0] for v in ds)
            if not n:
                row += ["", "", "", "", ""]
                continue
            f = sum(len(v[1]) for v in ds)
            known = [v for v in ds if v[2] is not None]          # days whose movement is known
            kn = sum(v[0] for v in known)
            kf, km = sum(len(v[1]) for v in known), sum(len(v[2] - v[1]) for v in known)
            row += [f"{len(ds)} ({len(known)})", f"{n / len(ds):.0f}", f"{f / n:.1%}",
                    f"{km / kn:.1%}" if kn else "", f"{max(0, kn - kf - km) / kn:.1%}" if kn else ""]
        body.append(row)
    out.append(table(["year", "HOI4 days", "HOI4 divisions", "HOI4 in battle", "HOI4 moved", "HOI4 idle",
                      "ours days", "ours divisions", "ours in battle", "ours moved", "ours idle"], body))
    return out


CSS = """body{font:14px/1.45 system-ui,Segoe UI,sans-serif;margin:24px auto;max-width:1500px;color:#222;padding:0 16px}
h1{margin-bottom:0}h2{border-bottom:2px solid #ccc;padding-bottom:4px;margin-top:36px}
table{border-collapse:collapse;margin:8px 0 16px}td,th{border:1px solid #ddd;padding:3px 8px;vertical-align:top;text-align:left}
th{background:#f3f3f3}img{max-width:100%}.none{color:#999}.pair{display:flex;gap:8px}.pair>div{flex:1}
.map{width:100%;image-rendering:pixelated}.key span{display:inline-block;padding:0 8px;color:#fff;border-radius:3px}
code{background:#f3f3f3;padding:0 3px}"""


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("hoi4", help="hoi4-recorder recording (name or path)")
    ap.add_argument("ours", nargs="?", help="our recording (name or path; default the newest)")
    ap.add_argument("--out", help="the HTML file to write")
    ap.add_argument("--majors", default=",".join(MAJORS))
    ap.add_argument("--no-maps", action="store_true")
    a = ap.parse_args()
    majors = [t.strip() for t in a.majors.split(",") if t.strip()]
    hoi4 = Run(find(HOI4_ROOT, a.hoi4), "hoi4")
    ours = Run(find(OURS_ROOT, a.ours), "ours")
    import matplotlib
    matplotlib.use("Agg")

    parts = [f"<!DOCTYPE html><html><head><meta charset='utf-8'><title>Benchmark: {esc(hoi4.name)} vs {esc(ours.name)}</title>"
             f"<style>{CSS}</style></head><body>",
             f"<h1>HOI4 against ours</h1><p class='key'><span style='background:{HOI4_COLOUR}'>HOI4</span> {esc(hoi4.path)}, "
             f"{hoi4.first} &rarr; {hoi4.last}<br><span style='background:{OURS_COLOUR}'>ours</span> {esc(ours.path)}, "
             f"{ours.first} &rarr; {ours.last}</p>",
             "<p>A rough benchmark, not a 1:1 test: two observer games of the same years, one each. Single runs of HOI4 "
             "differ a lot between themselves too, so read big gaps, not small ones.</p>"]
    for section in (speed_section(hoi4, ours), wars_section(hoi4, ours, majors), countries_section(hoi4, ours),
                    governments_section(hoi4, ours, majors), majors_section(hoi4, ours, majors),
                    territory_section(hoi4, ours, majors, not a.no_maps), battles_section(hoi4, ours),
                    activity_section(hoi4, ours), fronts_section(hoi4, ours, majors)):
        parts += section
    parts.append("</body></html>")
    out = a.out or os.path.join(OURS_ROOT, "benchmark", f"{hoi4.name}_vs_{ours.name}.html")
    os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
    with open(out, "w", encoding="utf-8") as f:
        f.write("\n".join(parts))
    print(out)


if __name__ == "__main__":
    main()
