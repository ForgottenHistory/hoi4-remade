"""Read a recording and say what looks wrong. Start here; dig in with the commands each finding names.

    python report.py [REC]                       # the brief: outcome, findings (most severe first), the sections there are
    python report.py [REC] --section war-ai,ai   # those sections in full (a slug or part of one; see the brief's list)
    python report.py [REC] --all                 # the brief, then every section
    python report.py [REC] --json                # outcome, findings and sections as JSON
    options: --country TAG (only its divisions, plans and AI), --stuck HOURS, --top N

A finding is a named check (CHECKS below: its name, severity and what it means) with how often it fired, the worst
examples and the command that shows more. A new check: add it to CHECKS and call F.add where the data is.
Provinces print with their names (names.py, from Hoi4Data).
"""
import argparse
import json
import re
from collections import Counter, defaultdict

import _engine  # noqa: F401  (engine tools on the path, Recordings/ as the root)
import names as names_
import rec


def hours(n):
    return f"{n / 24:.1f}d" if n >= 48 else f"{n}h"


# --- output: sections and findings ----------------------------------------------------------------------

def slug(title):
    return re.sub(r"[^a-z0-9]+", "-", title.split(" (")[0].lower()).strip("-")


class Out:
    """Collects the report's lines by section: a line starting with '## ' opens a section."""

    def __init__(self):
        self.sections = [["overview", "Overview", []]]

    def __call__(self, *args, sep=" ", end="\n"):
        text = sep.join(str(x) for x in args) + (end if end != "\n" else "")
        for ln in text.split("\n"):
            if ln.startswith("## "):
                while self.sections[-1][2] and not self.sections[-1][2][-1]:
                    self.sections[-1][2].pop()
                self.sections.append([slug(ln[3:]), ln[3:], []])
            elif ln or self.sections[-1][2]:
                self.sections[-1][2].append(ln)

    def get(self, key):
        return next((s for s in self.sections if s[0] == key), None)


# name -> (severity, what it means). error: broken; warn: likely wrong, look first; info: worth knowing.
CHECKS = {
    "log-errors": ("error", "errors or exceptions logged during the session"),
    "log-warnings": ("warn", "warnings logged during the session"),
    "plan-off-line": ("warn", "battle plans with divisions away from the line or unslotted for --stuck hours or more"),
    "division-stuck": ("warn", "divisions idle off their plan slot for --stuck hours or more"),
    "division-thrash": ("warn", "divisions given 4+ new destinations in one day"),
    "army-outside-plan": ("warn", "player army divisions not in their army's plan"),
    "attack-low-odds": ("warn", "AI attacks launched below the 0.6 odds floor"),
    "attack-no-effect": ("info", "share of AI attacks where nothing happened within 10 days"),
    "main-effort-no-route": ("warn", "AI main efforts picked with no route to them (score 0): the country aims where it cannot go"),
    "offensive-stale": ("info", "AI offensives given up as stale"),
    "manpower-empty": ("warn", "countries whose manpower pool ran dry"),
    "script-missing": ("info", "script triggers/effects the game lacks (content called them, they returned false)"),
    "event-trigger-failed": ("info", "events fired whose trigger failed"),
    "path-not-found": ("info", "battle plan path searches that found no path"),
    "design-failed": ("info", "AI division designs it could not make"),
    "battle-long": ("info", "battles lasting 60 days or more"),
    "perf-slow-days": ("warn", "game days whose simulation took 3x the median or more (the first two days' start-up left out)"),
    "perf-growth": ("info", "simulation ms per day, last month against the first"),
}
SEVERITY = {"error": 0, "warn": 1, "info": 2}


class Findings:
    def __init__(self):
        self.items = []

    def add(self, check, summary, drill="", examples=(), count=1, severity=None):
        sev, _ = CHECKS[check]
        self.items.append({"severity": severity or sev, "check": check, "count": count, "summary": summary,
                           "examples": list(examples)[:3], "drill": drill})

    def sorted(self):
        return sorted(self.items, key=lambda f: (SEVERITY[f["severity"]], -f["count"]))


class Metrics:
    """Key figures of a run, for compare.py. A 'rate' is per game month (30 days), so runs of different
    lengths compare; a 'share' is 0..1; a 'value' is as it is (ms, counts at the end)."""

    def __init__(self):
        self.items = {}  # name -> (kind, value, what)
        self.months = 1.0
        self.end_date = "?"

    def rate(self, name, count, what):
        self.items[name] = ("rate", count / max(self.months, 1e-9), what)

    def share(self, name, part, whole, what):
        if whole:
            self.items[name] = ("share", part / whole, what)

    def value(self, name, v, what):
        self.items[name] = ("value", v, what)


def main():
    rec.setup_stdout()
    ap = argparse.ArgumentParser()
    ap.add_argument("rec", nargs="?")
    ap.add_argument("--country", help="only this country's divisions, plans and AI")
    ap.add_argument("--stuck", type=int, default=24, help="hours idle off its slot before a division counts as stuck")
    ap.add_argument("--top", type=int, default=12)
    ap.add_argument("--section", help="print these sections in full (comma-separated slugs or parts of them)")
    ap.add_argument("--all", action="store_true", help="the brief, then every section")
    ap.add_argument("--json", action="store_true", help="outcome, findings and sections as JSON")
    a = ap.parse_args()
    path = rec.find(a.rec)
    out, F, M = analyse(path, a.country, a.stuck, a.top)
    render(a, out, F, M, path)


def analyse(path, only=None, stuck=24, top=12):
    """The report of the recording at PATH: (Out with the sections, Findings, Metrics). Prints nothing."""
    a = argparse.Namespace(stuck=stuck, top=top)
    m = rec.meta(path)
    player = m.get("player", "")
    out = Out()
    F = Findings()
    M = Metrics()
    N = names_.Names(path)
    REC = path.replace(chr(92), "/").rstrip("/").split("/")[-1]
    R = f"report.py {REC}" + (f" --country {only}" if only else "")  # the drill commands' prefix
    U = f"unit.py {REC}"

    _, divs = rec.load(path, "divisions")
    _, plans = rec.load(path, "plans")
    _, notes = rec.load(path, "notes")
    _, battles = rec.load(path, "battles")
    _, control = rec.load(path, "control")
    _, cmds = rec.load(path, "commands")
    _, log = rec.load(path, "log")
    # a session stopped mid-write can leave a cut-off last row: keep only complete ones
    divs, plans, notes, battles, control, cmds, log = (
        [r for r in f if r.get("tick", "").isdigit() and all(v != "" for k, v in list(r.items())[:3])]
        for f in (divs, plans, notes, battles, control, cmds, log))
    last_tick = max([int(r["tick"]) for f in (divs, plans, notes, battles, control, cmds, log) for r in f[-1:]] or [0])
    first_tick = int(m.get("start_tick", 0))
    M.months = max(1, last_tick - first_tick) / (24 * 30)
    M.value("game_days", (last_tick - first_tick) / 24, "game days recorded")
    end_date = next((f[-1]["date"] for f in (divs, notes, battles, plans) if f), "?")
    M.end_date = end_date

    out(f"# {path}")
    out(f"player {player or '(none)'}, {m.get('start', '?')} -> {end_date} ({hours(last_tick - first_tick)} of game time)")
    out(f"rows: divisions {len(divs)}, plans {len(plans)}, battles {len(battles)}, notes {len(notes)}, "
          f"control {len(control)}, commands {len(cmds)}, log {len(log)}")

    # --- log ---------------------------------------------------------------------------------------
    out("\n## Log")
    if not log:
        out("no warnings or errors")
    else:
        groups = Counter()
        first = {}
        for r in log:
            key = (r["level"], re.sub(r"\d+", "#", r["message"])[:160])
            groups[key] += 1
            first.setdefault(key, r)
        for (level, msg), n in groups.most_common(a.top):
            f = first[(level, msg)]
            out(f"{n:6}x {level:9} first {f['date']}: {f['message'][:200]}")
        for check, is_err in (("log-errors", True), ("log-warnings", False)):
            g = [(n, k) for k, n in groups.most_common() if (k[0].lower() in ("error", "exception", "assert")) == is_err]
            if g:
                F.add(check, f"{sum(n for n, _ in g)} lines, {len(g)} kinds", f"{R} --section log",
                      [f"{n}x first {first[k]['date']}: {first[k]['message'][:160]}" for n, k in g], count=sum(n for n, _ in g))

    # --- division timelines --------------------------------------------------------------------------
    cur = {}           # id -> row
    since = {}         # id -> tick the current (province, slot, state) began
    stuck = []         # (hours, id, row) idle off its slot
    dest_changes = defaultdict(Counter)  # id -> day -> redirects
    player_army_plans = defaultdict(set)  # army -> plan ids alive (from plans rows)
    gone = {}

    def close(uid, now):
        r = cur.get(uid)
        if r and r["plan"] != "0" and r["slot"] != "0" and r["province"] != r["slot"] and r["state"] == "idle":
            dur = now - since[uid]
            if dur >= a.stuck:
                stuck.append((dur, uid, r, since[uid]))

    for r in divs:
        uid, t = int(r["id"]), int(r["tick"])
        if only and r["tag"] != only:
            continue
        if r["why"] == "gone":
            close(uid, t)
            gone[uid] = r
            cur.pop(uid, None)
            continue
        old = cur.get(uid)
        if old is None or (old["province"], old["slot"], old["state"], old["plan"]) != (r["province"], r["slot"], r["state"], r["plan"]):
            if old is not None:
                close(uid, t)
            since[uid] = t
        if old is not None and r["dest"] != "0" and r["dest"] != old["dest"] and old["dest"] != "0":
            dest_changes[uid][t // 24] += 1
        cur[uid] = r
    for uid in list(cur):
        close(uid, last_tick)

    # --- plans ---------------------------------------------------------------------------------------
    out("\n## Plans")
    by_plan = defaultdict(list)
    for r in plans:
        by_plan[int(r["plan"])].append(r)
    shown = 0
    problems = []
    plan_bad = []
    for pid, rows in sorted(by_plan.items()):
        live = [r for r in rows if r["owner"] != "removed" and r["owner"] != ""]
        if not live:
            continue
        head = live[0]
        if only and head["owner"] != only:
            continue
        if head["ai"] == "0":
            player_army_plans[head["army"]].add(pid)
        # Hours with divisions away (idle, not on their slot) or unslotted, from the change rows
        away_h = unslot_h = 0
        worst_away = (0, None)
        for i, r in enumerate(rows):
            if r["owner"] in ("removed", ""):
                continue
            nxt = int(rows[i + 1]["tick"]) if i + 1 < len(rows) else last_tick
            dur = nxt - int(r["tick"])
            if int(r["away"] or 0) > 0:
                away_h += dur
                if dur > worst_away[0]:
                    worst_away = (dur, r)
            if int(r["unslotted"] or 0) > 0:
                unslot_h += dur
        end = rows[-1]
        removed = end["owner"] == "removed"
        lifetime = (int(end["tick"]) if removed else last_tick) - int(head["tick"])
        peak = max(int(r["divisions"] or 0) for r in live)
        last = live[-1]
        line = (f"plan {pid:4} {'AI ' if head['ai'] == '1' else 'you'} {head['owner']} vs {head['country']}"
                f"{' army ' + head['army'] if head['ai'] == '0' else ''}: {hours(lifetime)}{' (removed)' if removed else ''}, "
                f"divisions {last['divisions']} (peak {peak}), last: {last['holding']} holding {last['marching']} marching "
                f"{last['away']} away {last['unslotted']} unslotted, fronts {last['fronts']}, {len(live)} changes")
        bad = away_h >= a.stuck or unslot_h >= a.stuck
        if bad:
            plan_bad.append((away_h + unslot_h, pid, head["owner"], head["country"], away_h, unslot_h))
            problems.append(line + f"\n      ! divisions away from the line for {hours(away_h)}"
                            + (f" (longest {hours(worst_away[0])} from {worst_away[1]['date']}: {worst_away[1]['away']} away)" if worst_away[1] else "")
                            + (f", unslotted for {hours(unslot_h)}" if unslot_h else ""))
        if head["ai"] == "0" or bad:
            if shown < a.top or bad:
                out(line if not bad else problems[-1])
                shown += 1
    ai_plans = sum(1 for rows in by_plan.values() if rows and rows[0]["ai"] == "1")
    out(f"{len(by_plan)} plans ({ai_plans} AI); {len(problems)} with divisions off the line for {a.stuck}h or more")
    if plan_bad:
        plan_bad.sort(reverse=True)
        lives = sum(1 for rows in by_plan.values() if rows and (not only or rows[0]["owner"] == only))
        F.add("plan-off-line", f"{len(plan_bad)} of {lives} plans", f"{R} --section plans",
              [f"plan {pid} {o} vs {c}: away {hours(aw)}, unslotted {hours(un)}" for _, pid, o, c, aw, un in plan_bad],
              count=len(plan_bad))

    # --- stuck and thrashing --------------------------------------------------------------------------
    out(f"\n## Stuck divisions (idle off their plan slot for {a.stuck}h or more)")
    stuck.sort(key=lambda s: -s[0])
    if not stuck:
        out("none")
    for dur, uid, r, start in stuck[: a.top]:
        out(f"{uid:6} {r['tag']} plan {r['plan']}: idle at {N.prov(r['province'])} for {hours(dur)} from tick {start}, its slot is {N.prov(r['slot'])}")
    if len(stuck) > a.top:
        out(f"... {len(stuck) - a.top} more")
    if stuck:
        F.add("division-stuck", f"{len(stuck)} spells, {len({s[1] for s in stuck})} divisions, longest {hours(stuck[0][0])}",
              f"{U} {stuck[0][1]}",
              [f"{uid} {r['tag']} idle at {N.prov(r['province'])} for {hours(d)}, slot {N.prov(r['slot'])}" for d, uid, r, _ in stuck],
              count=len(stuck))

    out("\n## Thrashing divisions (4+ new destinations in one day)")
    thrash = sorted(((n, uid, day) for uid, days in dest_changes.items() for day, n in days.items() if n >= 4), reverse=True)
    if not thrash:
        out("none")
    for n, uid, day in thrash[: a.top]:
        tag = (cur.get(uid) or gone.get(uid) or {}).get("tag", "?")
        out(f"{uid:6} {tag}: {n} new destinations on day {day}")
    if thrash:
        tag0 = lambda uid: (cur.get(uid) or gone.get(uid) or {}).get("tag", "?")
        F.add("division-thrash", f"{len(thrash)} division-days, worst {thrash[0][0]} destinations in a day",
              f"{U} {thrash[0][1]}", [f"{uid} {tag0(uid)}: {n} on day {day}" for n, uid, day in thrash], count=len(thrash))

    # --- player armies outside their plan ----------------------------------------------------------------
    out("\n## Army outside plan (your army's divisions without a plan while their army has one)")
    found = 0
    state = {}
    for r in divs:
        if player and r["tag"] != player or r["why"] == "gone":
            continue
        state[int(r["id"])] = (int(r["tick"]), r)
    for uid, (t, r) in sorted(state.items()):
        if r["army"] != "0" and r["plan"] == "0" and player_army_plans.get(r["army"]) and not r["state"].startswith("manual"):
            out(f"{uid:6} army {r['army']} at {r['province']} ({r['state']}) since tick {t}: not in plan(s) {sorted(player_army_plans[r['army']])}")
            found += 1
            if found >= a.top:
                break
    if not found:
        out("none at the end of the recording")
    else:
        F.add("army-outside-plan", f"{found}{'+' if found >= a.top else ''} divisions at the end",
              f"{R} --section army-outside-plan", count=found)

    # --- AI ------------------------------------------------------------------------------------------------
    out("\n## AI")
    ai = [r for r in notes if r["system"] == "ai" and (not only or r["country"] == only)]
    kinds = defaultdict(Counter)
    for r in ai:
        kinds[r["country"]][r["kind"]] += 1
    if not ai:
        out("no AI decisions recorded (no AI country at war?)")
    else:
        out(f"{'country':8} {'attack':>7} {'bold':>6} {'hold':>7} {'brkoff':>7} {'nofront':>8}")
        for c, k in sorted(kinds.items(), key=lambda kv: -(kv[1]["attack"] + kv[1]["attack_bold"]))[: a.top]:
            out(f"{c:8} {k['attack']:7} {k['attack_bold']:6} {k['hold']:7} {k['break_off']:7} {k['no_front']:8}")

        # How each attack ended: the target taken, the division broke off, retreated, died, or nothing yet
        taken = defaultdict(list)  # province -> ticks it changed to tag
        for r in control:
            taken[(r["province"], r["to"])].append(int(r["tick"]))
        unit_notes = defaultdict(list)
        for r in notes:
            if r["unit"] != "0":
                unit_notes[r["unit"]].append(r)
        died = {str(uid): int(r["tick"]) for uid, r in gone.items()}
        outcome = Counter()
        bad_odds = []
        for r in ai:
            if r["kind"] not in ("attack", "attack_bold"):
                continue
            t = int(r["tick"])
            window = t + 24 * 10
            res = "pending" if window > last_tick else "nothing in 10 days"
            if any(t <= x <= window for x in taken.get((r["target"], r["country"]), [])):
                res = "target taken"
            else:
                for n in unit_notes.get(r["unit"], []):
                    nt = int(n["tick"])
                    if t < nt <= window and n["kind"] in ("break_off", "retreat", "destroyed", "trapped", "overrun"):
                        res = n["kind"]
                        break
            if res == "nothing in 10 days" and r["unit"] in died and t < died[r["unit"]] <= window:
                res = "died"
            outcome[(r["kind"], res)] += 1
            mo = re.search(r"odds ([\d.]+)", r["text"])
            if mo and float(mo.group(1)) < 0.6:
                bad_odds.append(r)
        out("attack outcomes (within 10 days):")
        for (kind, res), n in sorted(outcome.items(), key=lambda kv: (kv[0][0], -kv[1])):
            out(f"  {kind:12} {res:20} {n}")
        if bad_odds:
            out(f"  ! {len(bad_odds)} attacks below the 0.6 floor, e.g. {bad_odds[0]['date']} unit {bad_odds[0]['unit']}: {bad_odds[0]['text']}")
            F.add("attack-low-odds", f"{len(bad_odds)} attacks", f"{U} {bad_odds[0]['unit']}",
                  [f"{r['date']} {r['country']} unit {r['unit']}: {N.text(r['text'])[:160]}" for r in bad_odds], count=len(bad_odds))
        settled = sum(n for (k, res), n in outcome.items() if res != "pending")
        idle_ = sum(n for (k, res), n in outcome.items() if res == "nothing in 10 days")
        if settled >= 20 and idle_ / settled >= 0.4:
            F.add("attack-no-effect", f"{idle_} of {settled} attacks ({idle_ / settled:.0%}) changed nothing within 10 days",
                  f"{R} --section ai", count=idle_, severity="warn" if idle_ / settled >= 0.6 else None)
        pools = [r for r in ai if r["kind"] == "pool"]
        if pools:
            out("last pool per country:", "; ".join(f"{r['country']} {r['text']}" for r in
                                                       {r["country"]: r for r in pools}.values()
                                                       if not only or r["country"] == only)[:900])

    # --- combat -------------------------------------------------------------------------------------------
    out("\n## Combat")
    combat = [r for r in notes if r["system"] == "combat" and (not only or r["country"] == only)]
    lost = defaultdict(Counter)
    for r in combat:
        lost[r["country"]][r["kind"]] += 1
    if not combat:
        out("no retreats or losses")
    for c, k in sorted(lost.items(), key=lambda kv: -kv[1]["destroyed"])[: a.top]:
        out(f"{c:8} destroyed {k['destroyed']:4}  retreats {k['retreat']:4}  trapped {k['trapped']:3}  overrun {k['overrun']:3}")
    runs = {}
    longest = []
    for r in battles:
        t, key = int(r["tick"]), r["to"]
        run = runs.get(key)
        if run and t - run[1] <= 1:
            run[1] = t
            run[3] = r
        else:
            if run:
                longest.append(run)
            runs[key] = [t, t, r, r]
    longest.extend(runs.values())
    longest.sort(key=lambda x: -(x[1] - x[0]))
    if longest:
        out("longest battles:")
        for s, e, r0, r1 in longest[:5]:
            out(f"  at {N.prov(r0['to'])} from {N.prov(r0['from'])}: {hours(e - s + 1)} from {r0['date']}, bar {r0['percent']}% -> {r1['percent']}%, "
                  f"{len(rec.ids(r1['attackers']))} vs {len(rec.ids(r1['defenders']))}")
        long_ = [x for x in longest if x[1] - x[0] + 1 >= 60 * 24]
        if long_:
            F.add("battle-long", f"{len(long_)} battles, longest {hours(long_[0][1] - long_[0][0] + 1)}",
                  f"battles.py {REC}",
                  [f"at {N.prov(r0['to'])} from {r0['date']} for {hours(e - s + 1)}, {len(rec.ids(r1['attackers']))} vs "
                   f"{len(rec.ids(r1['defenders']))}" for s, e, r0, r1 in long_], count=len(long_))

    # --- naval battles (Hoi4Navy.Battles: naval_battles.tsv every hour, notes naval/battle_end and sunk) -----
    out("\n## Naval battles")
    _, nb = rec.load(path, "naval_battles")
    nb = [r for r in nb if r.get("tick", "").isdigit() and r.get("side") in ("0", "1")]
    if not nb:
        out("none")
    else:
        last = {}
        for r in nb:
            last[(r["battle"], r["side"])] = r
        ends = {re.match(r"battle (\d+)", r["text"]).group(1): r["text"] for r in notes
                if r["system"] == "naval" and r["kind"] == "battle_end" and re.match(r"battle (\d+)", r["text"])}
        sunk = Counter((r["country"], r["text"].split(" (")[1].split(")")[0]) for r in notes
                       if r["system"] == "naval" and r["kind"] == "sunk" and " (" in r["text"])
        # convoy raids are battles too (the start note: "... against ITA 4 convoys"): counted in ## Convoys
        raids = {m.group(1) for r in notes if r["system"] == "naval" and r["kind"] == "battle"
                 for m in [re.match(r"battle (\d+): .* against \w+ \d+ convoys$", r["text"])] if m}
        for b in sorted({k[0] for k in last}, key=int):
            s0, s1 = last.get((b, "0")), last.get((b, "1"))
            if not s0 or not s1 or b in raids:
                continue
            state = "over" if b in ends else "going on"
            out(f"battle {b} at {s0['province']}: {s1['tag']} caught {s0['tag']}, {hours(int(s0['hour']) + 1)} ({state}); "
                  f"sunk {s0['tag']} {s0['sunk']}, {s1['tag']} {s1['sunk']}; escaped {s0['escaped']} and {s1['escaped']}; "
                  f"HP lost {s0['hp_lost']} and {s1['hp_lost']}")
        if sunk:
            out("ships sunk: " + ", ".join(f"{c} {n} {t}" for (c, t), n in sunk.most_common()))
        if raids:
            out(f"(and {len(raids)} convoy raids: ## Convoys)")

    out("\n## Convoys")
    _, cv = rec.load(path, "convoys")
    cv = [r for r in cv if r.get("tick", "").isdigit()]
    cnotes = [r for r in notes if r["system"] == "convoy"]
    if not cv and not cnotes:
        out("none")
    else:
        first, lastc = {}, {}
        for r in cv:
            first.setdefault(r["tag"], r)
            lastc[r["tag"]] = r
        kinds = Counter((r["country"], r["kind"]) for r in cnotes)
        sunk_by = Counter()
        for r in cnotes:
            m = re.match(r"(\d+) of (\d+) convoys sunk", r["text"]) if r["kind"] == "raid_end" else None
            if m:
                sunk_by[r["country"]] += int(m.group(1))
        shown = [t for t in lastc if int(lastc[t]["lost"]) > 0 or int(lastc[t]["need"]) > 0 or kinds[(t, "raid")]]
        for t in sorted(shown, key=lambda t: -int(lastc[t]["lost"])):
            f, l = first[t], lastc[t]
            out(f"{t:4} convoys {f['convoys']} -> {l['convoys']} (lost {l['lost']}, efficiency {l['efficiency']}); "
                  f"sea supply {l['assigned']}/{l['need']} on {l['routes']} routes; at sea {l['at_sea']}; raids made "
                  f"{kinds[(t, 'raid')]}; transfers hit {kinds[(t, 'transfer_hit')]}, lost at sea {kinds[(t, 'lost_at_sea')]}, "
                  f"waited for convoys {kinds[(t, 'no_convoys')]}")
        escorts = sum(1 for r in cnotes if r["kind"] == "escort_joins")
        out(f"raids {sum(1 for r in cnotes if r['kind'] == 'raid')}, convoys sunk in them "
              f"{sum(sunk_by.values())}, escorts joining {escorts}")

    # --- naval dominance (naval/control notes) and invasions (invasion notes) ----------------------------------
    out("\n## Naval control and invasions")
    naval_control = [r for r in notes if r["system"] == "naval" and r["kind"] == "control"]
    inv = [r for r in notes if r["system"] == "invasion"]
    blocked = Counter(r["country"] for r in notes if r["system"] == "convoy" and r["kind"] in ("route_blocked", "sea_blocked"))
    if not naval_control and not inv:
        out("none")
    last_control = {}
    for r in naval_control:
        m = re.match(r"region (\d+) (.*?): (\w[\w ]*?) \(", r["text"])
        if m:
            last_control[(m.group(1), r["country"])] = (m.group(2), m.group(3), r["date"])
    for (region, tag), (name, state, date) in sorted(last_control.items(), key=lambda kv: (int(kv[0][0]), kv[0][1])):
        if state != "contested":
            out(f"region {region} {name}: {tag} {state} (since {date})")
    if blocked:
        out("convoys blocked by enemy control: " + ", ".join(f"{c} {n}" for c, n in blocked.most_common()))
    for r in inv:
        if r["kind"] in ("plan", "launch", "end", "cancel"):
            out(f"{r['date']} {r['country']} {r['kind']}: {r['text']}")

    # --- territory and commands -----------------------------------------------------------------------------
    out("\n## Territory")
    gain, loss = Counter(), Counter()
    for r in control:
        gain[r["to"]] += 1
        loss[r["from"]] += 1
    if not control:
        out("no province changed hands")
    for c in sorted(set(gain) | set(loss), key=lambda c: -(gain[c] - loss[c]))[: a.top]:
        out(f"{c:8} +{gain[c]:4} -{loss[c]:4}")

    # --- manpower: reinforcement notes (Hoi4Manpower), "N divisions, M men, pool P" ------------------------
    out("\n## Manpower (reinforcement)")
    spent, days, pool_first, pool_last = Counter(), Counter(), {}, {}
    for r in notes:
        if r["system"] != "manpower" or r["kind"] != "reinforce" or (only and r["country"] != only):
            continue
        m_ = re.match(r"(\d+) divisions, (\d+) men, pool (-?\d+)", r["text"])
        if not m_:
            continue
        c = r["country"]
        spent[c] += int(m_.group(2))
        days[c] += 1
        pool_first.setdefault(c, int(m_.group(3)) + int(m_.group(2)))
        pool_last[c] = int(m_.group(3))
    if not spent:
        out("no reinforcement")
    for c, n in spent.most_common(a.top):
        dry = "  POOL EMPTY" if pool_last[c] <= 0 else ""
        out(f"{c:8} {n:9,} men over {days[c]:4} days, pool {pool_first[c]:,} -> {pool_last[c]:,}{dry}")
    dry_ = [c for c in spent if pool_last[c] <= 0]
    if dry_:
        F.add("manpower-empty", ", ".join(N.tag(c) for c in dry_), f"{R} --section manpower", count=len(dry_))

    # --- equipment: weekly notes (Hoi4Equipment), "made A=n ... | delivered A=n ... | stock A=n ..." --------------
    out("\n## Equipment (made / delivered to divisions over the recording, last stockpile)")
    eq_made, eq_given, eq_stock = defaultdict(Counter), defaultdict(Counter), {}
    for r in notes:
        if r["system"] != "equipment" or r["kind"] != "week":
            continue
        parts = r["text"].split(" | ")
        if len(parts) != 3:
            continue
        pairs = lambda s: {k: int(v) for k, v in re.findall(r"(\w+)=(-?\d+)", s)}
        eq_made[r["country"]].update(pairs(parts[0]))
        eq_given[r["country"]].update(pairs(parts[1]))
        eq_stock[r["country"]] = pairs(parts[2])
    if not eq_made and not eq_given:
        out("no equipment notes")
    shown = [player] if player in eq_made or player in eq_given else []
    shown += [c for c, _ in Counter({c: sum(v.values()) for c, v in eq_made.items()}).most_common(a.top) if c != player]
    for c in shown[: a.top]:
        arch = sorted(set(eq_made[c]) | set(eq_given[c]) | set(eq_stock.get(c, {})))
        cells = ", ".join(f"{x.replace('_equipment', '').replace('_chassis', '').replace('_', ' ')} "
                          f"{eq_made[c][x]:,}/{eq_given[c][x]:,}/{eq_stock.get(c, {}).get(x, 0):,}" for x in arch)
        out(f"{c:8} {cells}")

    # --- equipment lost in the field: weekly notes (Hoi4Equipment), "combat A=n ... | attrition A=n ..." ----------
    lost_c, lost_t = defaultdict(Counter), defaultdict(Counter)
    for r in notes:
        if r["system"] != "equipment" or r["kind"] != "losses":
            continue
        c, _, t = r["text"].partition(" | attrition")
        lost_c[r["country"]].update({k: int(v) for k, v in re.findall(r"(\w+)=(-?\d+)", c)})
        lost_t[r["country"]].update({k: int(v) for k, v in re.findall(r"(\w+)=(-?\d+)", t)})
    if lost_c or lost_t:
        out("\n## Equipment lost (in combat / to attrition over the recording; attrition's share of the losses)")
        total = Counter({c: sum(lost_c[c].values()) + sum(lost_t[c].values()) for c in set(lost_c) | set(lost_t)})
        shown = [player] if player in total else []
        shown += [c for c, _ in total.most_common(a.top) if c != player]
        for c in shown[: a.top]:
            arch = sorted(set(lost_c[c]) | set(lost_t[c]), key=lambda x: -(lost_c[c][x] + lost_t[c][x]))
            cells = ", ".join(f"{x.replace('_equipment', '').replace('_chassis', '').replace('_', ' ')} "
                              f"{lost_c[c][x]:,}/{lost_t[c][x]:,} ({100 * lost_t[c][x] / max(1, lost_c[c][x] + lost_t[c][x]):.0f}%)"
                              for x in arch[:6])
            out(f"{c:8} {cells}")

    # --- equipment versions: weekly notes (Hoi4Equipment), "upgraded A=n ... | field A: v=n v=n; A: ..." -------
    ups, field = defaultdict(Counter), {}
    for r in notes:
        if r["system"] != "equipment" or r["kind"] != "versions":
            continue
        up, _, f = r["text"].partition(" | field")
        ups[r["country"]].update({k: int(v) for k, v in re.findall(r"(\w+)=(-?\d+)", up)})
        field[r["country"]] = f.strip()
    if ups or field:
        out("\n## Equipment versions (upgraded in the field over the recording; what the field held last)")
        shown = [player] if player in field else []
        shown += [c for c, _ in Counter({c: sum(v.values()) for c, v in ups.items()}).most_common(a.top) if c != player]
        for c in shown[: a.top]:
            got = ", ".join(f"{k} {v:,}" for k, v in ups[c].most_common()) or "none"
            out(f"{c:8} upgraded {got}")
            if field.get(c):
                out(f"{'':8} field {field[c]}")

    # --- tank designs: the AI designer's notes (Hoi4TankDesigns), "TAG:Light Tank II 3 (spec): type modules | stats" ---
    tanks = [r for r in notes if r["system"] == "tank_design" and r["kind"] == "new"]
    if tanks:
        out(f"\n## Tank designs (the AI's new designs: {len(tanks)} by {len({r['country'] for r in tanks})} countries)")
        by = defaultdict(list)
        for r in tanks:
            by[r["country"]].append(r)
        shown = sorted(by, key=lambda c: -len(by[c]))[: a.top]
        for c in shown:
            for r in by[c][-6:]:
                name, _, rest = r["text"].partition(": ")
                stats = rest.split(" | ")[-1]
                out(f"{c:8} {r['date']}  {name:34} {stats}")
    out("\n## Production (last week's factories and lines; AI assignments over the recording)")
    prod_last, ai_assign = {}, Counter()
    for r in notes:
        if r["system"] != "production":
            continue
        if r["kind"] == "week":
            prod_last[r["country"]] = (r["date"], r["text"])
        elif r["kind"] == "ai_assign":
            m_ = re.match(r"\+(\d+)", r["text"])
            if m_:
                ai_assign[r["country"]] += int(m_.group(1))
    if not prod_last:
        out("no production notes")
    shown = [player] if player in prod_last else []
    by_factories = Counter({c: int(re.match(r"factories (\d+)", t).group(1)) for c, (_, t) in prod_last.items()})
    shown += [c for c, _ in by_factories.most_common(a.top) if c != player]
    for c in shown[: a.top]:
        d, t = prod_last[c]
        extra = f"  (AI assigned +{ai_assign[c]})" if ai_assign[c] else ""
        out(f"{c:8} {d}  {t.replace('_equipment', '').replace('_chassis', '')}{extra}")

    # --- construction: weekly notes (Hoi4Construction), "civ C mil M cg G free F | queue Q | built B | ..." ------
    out("\n## Construction (last week's civilian factories and queue; levels built over the recording)")
    con_last, built_by, ai_queued = {}, defaultdict(Counter), Counter()
    for r in notes:
        if r["system"] != "construction":
            continue
        if r["kind"] == "week":
            con_last[r["country"]] = (r["date"], r["text"])
        elif r["kind"] == "done":
            built_by[r["country"]][r["text"].split(" ")[0]] += 1
        elif r["kind"] == "ai_queue":
            ai_queued[r["country"]] += 1
    if not con_last:
        out("no construction notes")
    shown = [player] if player in con_last else []
    by_civ = Counter({c: int(re.match(r"civ (\d+)", t).group(1)) for c, (_, t) in con_last.items()})
    shown += [c for c, _ in by_civ.most_common(a.top) if c != player]
    for c in shown[: a.top]:
        d, t = con_last[c]
        parts = t.split(" | ")
        built = ", ".join(f"{k.replace('industrial_complex', 'civ').replace('arms_factory', 'mil')} +{n}" for k, n in sorted(built_by[c].items()))
        out(f"{c:8} {d}  {' | '.join(parts[:3])}  built: {built or '-'}  (AI queued {ai_queued[c]})")

    # --- deployment: weekly notes (Hoi4Deployment), "lines L started S training T equipment E | waiting W | ..." ---
    out("\n## Deployment (last week's training lines; divisions deployed over the recording)")
    dep_last, deployed, early, ai_lines = {}, Counter(), Counter(), Counter()
    for r in notes:
        if r["system"] != "deployment":
            continue
        if r["kind"] == "week":
            dep_last[r["country"]] = (r["date"], r["text"])
        elif r["kind"] == "deployed":
            deployed[r["country"]] += 1
            m = re.search(r"trained ([\d.]+)", r["text"])
            if m and float(m.group(1)) < 0.995:
                early[r["country"]] += 1
        elif r["kind"] == "ai_train":
            ai_lines[r["country"]] += int(r["text"].split(" ")[0])
    if not dep_last and not deployed:
        out("no deployment notes")
    countries_ = set(dep_last) | set(deployed)
    shown = [player] if player in countries_ else []
    shown += [c for c, _ in (deployed + Counter({c: 0 for c in countries_})).most_common(a.top) if c != player]
    for c in shown[: a.top]:
        d, t_ = dep_last.get(c, ("-", "no lines"))
        out(f"{c:8} {d}  {t_}  deployed {deployed[c]} (early {early[c]})  (AI ordered {ai_lines[c]})")

    # --- war: capitulations and peace deals (Hoi4War / Hoi4PeaceConference) ---------------------------
    out("\n## War (AI declarations, capitulations, peace deals)")
    war_notes = [r for r in notes if r["system"] in ("war", "ai_war") and r["kind"] != "sent_home"]
    if not war_notes:
        out("none")
    for r in war_notes[:80]:
        out(f"{r['date']}  {r['country']:6} {r['kind']:12} {r['text']}")
    if len(war_notes) > 80:
        out(f"... {len(war_notes) - 80} more")
    kinds = Counter(r["kind"] for r in war_notes)
    sent = sum(1 for r in notes if r["system"] == "war" and r["kind"] == "sent_home")
    if war_notes:
        out(f"totals: {dict(kinds)}, divisions sent home after peace: {sent}")

    # --- diplomacy: wars with sides, war goals, factions, subjects, pacts, answers (Hoi4Diplomacy) ---------
    out("\n## Diplomacy (wars and who joined, justifications, factions, subjects, pacts, answers)")
    dip = [r for r in notes if r["system"] == "diplomacy"]
    if not dip:
        out("none")
    for r in dip[:100]:
        out(f"{r['date']}  {r['country']:6} {r['kind']:16} {r['text']}")
    if len(dip) > 100:
        out(f"... {len(dip) - 100} more")
    if dip:
        out(f"totals: {dict(Counter(r['kind'] for r in dip))}")

    # --- activity: how divisions spend their time (state per division-hour) and how often they move --------
    window = 90 * 24
    since = max(first_tick, last_tick - window)
    out(f"\n## Activity (last {hours(last_tick - since)}: share of division-hours by state, province moves per division per day, mean organisation at the weekly snapshots)")
    spent = defaultdict(Counter)   # tag -> state -> hours
    moves = Counter()              # tag -> province changes
    orgs = defaultdict(list)       # tag -> organisation % at weekly snapshots
    cur = {}                       # unit -> (tick, tag, state, province)
    def close(u, until):
        t0, tag, st, _ = cur[u]
        lo = max(t0, since)
        if until > lo:
            spent[tag][st] += until - lo
    for r in divs:
        t = int(r["tick"])
        u = r["id"]
        if u in cur:
            close(u, t)
            if t >= since and r["province"] != cur[u][3] and r.get("why") != "gone":
                moves[cur[u][1]] += 1
        if r.get("why") == "gone":
            cur.pop(u, None)
            continue
        if t >= since and r.get("why") == "snap" and r.get("org", "").replace(".", "", 1).isdigit():
            orgs[r["tag"]].append(float(r["org"]))
        cur[u] = (t, r["tag"], r.get("state", "") or "?", r["province"])
    for u in list(cur):
        close(u, last_tick)
    groups = {"holding": ("idle", "defend"), "marching": ("march",), "attacking": ("ai_attack", "attack"),
              "retreating": ("retreat",)}
    rows = []
    activity_by = {}
    for tag, c in spent.items():
        total = sum(c.values())
        if total < 24 * 10 or (only and tag != only):
            continue
        shares = {g: sum(c[s] for s in ss) / total for g, ss in groups.items()}
        other = 1 - sum(shares.values())
        org = sum(orgs[tag]) / len(orgs[tag]) if orgs[tag] else float("nan")
        rows.append((total, tag, shares, other, moves[tag] * 24 / total, org))
        activity_by[tag] = (total, shares, other, moves[tag] * 24 / total)
    rows.sort(reverse=True)
    out(f"{'country':8} {'div-days':>8} {'holding':>8} {'marching':>9} {'attacking':>10} {'retreat':>8} {'other':>6} {'moves/div/day':>14} {'org':>5}")
    for total, tag, s, other, mpd, org in rows[:a.top + 8]:
        out(f"{tag:8} {total / 24:8.0f} {s['holding']:8.0%} {s['marching']:9.0%} {s['attacking']:10.0%} "
              f"{s['retreating']:8.0%} {other:6.0%} {mpd:14.2f} {org:4.0f}%")

    # --- war AI country layer: theatres, main efforts, armies (Hoi4BattlePlans.AICountry, Docs/war-ai.md) ---
    out("\n## War AI (main efforts; theatres and armies at each country's last plan, have/budget; plans and why)")
    aic = [r for r in notes if r["system"] == "ai_country" and (not only or r["country"] == only)]
    mains = [r for r in aic if r["kind"] == "main_effort"]
    if not aic:
        out("none")
    for r in mains[:40]:
        out(f"{r['date']}  {r['country']:6} {N.text(r['text'])[:400]}")
    if len(mains) > 40:
        out(f"... {len(mains) - 40} more main effort changes")
    noroute = [r for r in mains if re.search(r"route none, score 0\.00", r["text"])]
    if noroute:
        by_c = Counter(r["country"] for r in noroute)
        F.add("main-effort-no-route",
              f"{len(noroute)} of {len(mains)} main efforts: " + ", ".join(f"{c} {n}" for c, n in by_c.most_common(6)),
              f"{R} --section war-ai" + ("" if only else f" --country {by_c.most_common(1)[0][0]}"),
              [f"{r['date']} {r['country']}: {N.text(r['text'])[:180]}" for r in noroute], count=len(noroute))
    last, joined, reserved, disbanded, why = {}, Counter(), Counter(), Counter(), {}
    for r in aic:
        c = r["country"]
        if r["kind"] == "theatres":
            last[c] = r
            m = re.match(r"plan \((.*?)\):", r["text"])
            why.setdefault(c, Counter())[re.sub(r"\d+", "N", m.group(1)) if m else "daily"] += 1
        elif r["kind"] == "join":
            joined[c] += sum(int(x) for x in re.findall(r"\+(\d+)", r["text"]))
        elif r["kind"] == "reserve":
            reserved[c] += int(r["text"].split()[0])
        elif r["kind"] == "disband":
            disbanded[c] += 1
    for c, r in sorted(last.items(), key=lambda kv: -(joined[kv[0]] + reserved[kv[0]]))[:a.top + 8]:
        plans = ", ".join(f"{k} {n}" for k, n in why.get(c, Counter()).most_common(4))
        out(f"{c:6} plans {sum(why.get(c, Counter()).values())} ({plans}); joined {joined[c]}, to reserve {reserved[c]}, armies disbanded {disbanded[c]}; last {r['date']}: {r['text'][:600]}")

    # --- war AI reserve lines (Hoi4BattlePlans.AIDefence / AIReserves, Docs/war-ai.md "Reserve lines") ----
    out("\n## War AI reserve lines (solved per country: how often and why, the first and last)")
    rl = [r for r in notes if r["system"] == "ai_country" and r["kind"] == "reserve_lines" and (not only or r["country"] == only)]
    if not rl:
        out("none")
    by = defaultdict(list)
    for r in rl:
        by[r["country"]].append(r)
    for c, ls in sorted(by.items(), key=lambda kv: -len(kv[1]))[:a.top + 8]:
        whys = Counter(re.sub(r"[0-9]+", "N", r["text"].split(":")[0]) for r in ls)
        out(f"{c:6} {len(ls)} solves ({', '.join(f'{k} {n}' for k, n in whys.most_common(4))}); first {ls[0]['date']}: {ls[0]['text'][:400]}")
        if len(ls) > 1:
            out(f"{'':6} last {ls[-1]['date']}: {ls[-1]['text'][:400]}")

    # --- war AI offensives (Hoi4BattlePlans.AIOffensives, Docs/war-ai.md) ---------------
    out("\n## War AI offensives (picked; reached with median days; stale; out of reach; ended by others; picked waiting)")
    aio = [r for r in notes if r["system"] == "ai_offensive" and (not only or r["country"] == only)]
    off_total = Counter()
    if not aio:
        out("none")
    else:
        kinds, reach_days, waiting = defaultdict(Counter), defaultdict(list), Counter()
        for r in aio:
            c = r["country"]
            kinds[c][r["kind"]] += 1
            if r["kind"] == "reached":
                m = re.search(r"after (\d+) days", r["text"])
                if m:
                    reach_days[c].append(int(m.group(1)))
            elif r["kind"] == "pick" and "waiting" in r["text"]:
                waiting[c] += 1
        def line(tag, k, days, wait):
            days = sorted(days)
            med = days[len(days) // 2] if days else "-"
            out(f"{tag:6} picked {k['pick']:4}  reached {k['reached']:4} ({med} d)  stale {k['stale']:4}  "
                  f"out of reach {k['out_of_reach']:4}  ended {k['ended']:3}  waiting {wait:4}")
        total = Counter()
        for k in kinds.values():
            total.update(k)
        line("all", total, [d for v in reach_days.values() for d in v], sum(waiting.values()))
        off_total = total
        for c, k in sorted(kinds.items(), key=lambda kv: -kv[1]["pick"])[:a.top + 8]:
            line(c, k, reach_days[c], waiting[c])
        if total["stale"]:
            stale = [r for r in aio if r["kind"] == "stale"]
            F.add("offensive-stale", f"{total['stale']} of {total['pick']} picked offensives",
                  f"{R} --section war-ai-offensives",
                  [f"{r['date']} {r['country']} @{N.prov(r['province'])}: {r['text'][:140]}" for r in stale], count=total["stale"])

    # --- timing (Hoi4Simulation perf.tsv, one row per day) -----------------------------------------
    _, perf = rec.load(path, "perf")
    out("\n## Timing (per game day, ms)")
    if not perf:
        out("no perf.tsv")
    else:
        def f(r, k):
            try:
                return float(r[k])
            except ValueError:
                return 0.0
        systems = [k for k in perf[0] if k not in ("tick", "date", "sim_ms", "frames", "frame_ms_avg", "frame_ms_max", "wars", "divisions")
                   and not k.endswith("_max") and k not in ("plans_refresh", "plans_distribute", "plans_ai")]
        step = max(1, len(perf) // 12)
        out(f"{'date':14} {'wars':>4} {'divs':>5} {'sim_ms':>8} {'frame avg':>9} {'frame max':>9}  top systems")
        for i in range(0, len(perf), step):
            chunk = perf[i:i + step]
            top = sorted(systems, key=lambda k: -sum(f(r, k) for r in chunk))[:3]
            tops = ", ".join(f"{k} {sum(f(r, k) for r in chunk) / len(chunk):.1f}" for k in top)
            out(f"{chunk[0]['date'][:10]:14} {chunk[-1]['wars']:>4} {chunk[-1]['divisions']:>5} "
                  f"{sum(f(r, 'sim_ms') for r in chunk) / len(chunk):8.1f} "
                  f"{sum(f(r, 'frame_ms_avg') for r in chunk) / len(chunk):9.1f} "
                  f"{max(f(r, 'frame_ms_max') for r in chunk):9.1f}  {tops}")
        worst = max(perf, key=lambda r: f(r, "sim_ms"))
        out(f"slowest day {worst['date'][:10]}: {f(worst, 'sim_ms'):.1f} ms, {worst['wars']} wars, {worst['divisions']} divisions")
        for k in ("combat_h_max", "plans_h_max", "ai_h_max", "plans_refresh", "plans_distribute"):
            if k in perf[0]:
                w = max(perf, key=lambda r: f(r, k))
                out(f"worst {k}: {f(w, k):.1f} ms on {w['date'][:10]}")
        sims = sorted(f(r, "sim_ms") for r in perf)
        median = sims[len(sims) // 2]
        slow = sorted((r for r in perf[2:] if median > 0 and f(r, "sim_ms") >= 3 * median), key=lambda r: -f(r, "sim_ms"))
        if slow:
            def top_sys(r):
                return ", ".join(f"{k} {f(r, k):.0f}" for k in sorted(systems, key=lambda k: -f(r, k))[:3])
            F.add("perf-slow-days", f"{len(slow)} days at 3x the median ({median:.0f} ms) or more, worst {f(slow[0], 'sim_ms'):.0f} ms",
                  f"{R} --section timing",
                  [f"{r['date'][:10]} {f(r, 'sim_ms'):.0f} ms: {top_sys(r)}" for r in slow], count=len(slow))
        if len(perf) >= 60:
            head_, tail_ = perf[:30], perf[-30:]
            m0 = sum(f(r, "sim_ms") for r in head_) / 30
            m1 = sum(f(r, "sim_ms") for r in tail_) / 30
            grow = Counter({k: sum(f(r, k) for r in tail_) / 30 - sum(f(r, k) for r in head_) / 30 for k in systems})
            F.add("perf-growth", f"{m0:.0f} -> {m1:.0f} ms per day (x{m1 / max(m0, 0.01):.1f}), divisions "
                  f"{head_[0]['divisions']} -> {tail_[-1]['divisions']}; grew most: "
                  + ", ".join(f"{k} +{v:.0f}" for k, v in grow.most_common(3)),
                  f"{R} --section timing", severity="warn" if m1 > 2.5 * max(m0, 0.01) else None)
    # alloc.tsv: managed memory per system and the plans' parts (KB per game day), garbage collections per day
    _, alloc = rec.load(path, "alloc")
    if alloc:
        def g(r, k):
            try:
                return float(r[k])
            except (KeyError, ValueError, TypeError):
                return 0.0
        cols = [k for k in alloc[0] if k not in ("tick", "date", "total_kb", "gcs")]
        mean = {k: sum(g(r, k) for r in alloc) / len(alloc) for k in cols}
        out(f"\n## Allocations (KB per game day): total {sum(g(r, 'total_kb') for r in alloc) / len(alloc):.0f}"
              + (f", {sum(g(r, 'gcs') for r in alloc) / len(alloc):.1f} garbage collections a day" if "gcs" in alloc[0] else ""))
        for k, v in sorted(mean.items(), key=lambda kv: -kv[1])[:12]:
            if v >= 1:
                out(f"  {k:20} {v:8.0f}")

    # the battle plans' path searches per week (plans / paths notes)
    paths = [r for r in notes if r["system"] == "plans" and r["kind"] == "paths"]
    if paths:
        nums = [[int(x) for x in re.findall(r"\d+", r["text"])] for r in paths]
        n = len(nums)
        out(f"\n## Battle plans path searches (per game week, {n} weeks)")
        out(f"searches {sum(v[0] for v in nums) / n:.0f}, provinces explored {sum(v[1] for v in nums) / n:.0f} "
              f"({sum(v[1] for v in nums) / max(1, sum(v[0] for v in nums)):.0f} each), found none {sum(v[3] for v in nums) / n:.0f}"
              # older recordings also counted forbidden-set copies
              + (f", forbidden-set copies {sum(v[4] for v in nums) / n:.0f}" if all(len(v) > 4 for v in nums) else ""))

    # weekly cost notes: the recorder's own parts (engine SessionRecorder) and the decision AI's categories
    for system, label in (("plans", "Battle plans cost"), ("recording", "Recording cost"), ("decision_ai", "Decision AI cost")):
        rows = [r for r in notes if r["system"] == system and r["kind"] == "cost"]
        if not rows:
            continue
        out(f"\n## {label} (ms per game week)")
        parts = {}
        for r in rows:
            for name, ms in re.findall(r" ([A-Za-z_][\w]*) (\d+(?:\.\d+)?)", r["text"].split(":", 1)[-1]):
                parts.setdefault(name, []).append(float(ms))
        total = [float(r["text"].split()[0]) for r in rows]
        out(f"{len(rows)} weeks: mean {sum(total) / len(total):.1f}, first {total[0]:.1f}, last {total[-1]:.1f}")
        for name, v in sorted(parts.items(), key=lambda kv: -sum(kv[1]))[:12]:
            out(f"  {name:32} mean {sum(v) / len(rows):6.1f}  max {max(v):6.1f}")

    out("\n## Commands")
    for k, n in Counter(r["command"] for r in cmds).most_common():
        out(f"{n:7}  {k}")
    if not cmds:
        out("none")

    # --- content and AI gaps: what the scripts called that the game lacks, failed triggers, designs, paths ----
    out("\n## Gaps (script methods missing, event triggers failed, AI designs it could not make, paths not found)")
    gaps = (("script-missing", "script", "missing", lambda r: r["text"]),
            ("event-trigger-failed", "event", "trigger_failed", lambda r: r["text"]),
            ("design-failed", "army", "design_failed", lambda r: re.sub(r"\d+", "N", r["text"])),
            ("path-not-found", "plans", "no_path", lambda r: r["text"].split(",")[0]))
    any_gap = False
    for check, system, kind, key in gaps:
        rows_ = [r for r in notes if r["system"] == system and r["kind"] == kind and (not only or r["country"] in (only, "-"))]
        if not rows_:
            continue
        any_gap = True
        by_key = Counter(key(r) for r in rows_)
        out(f"{check}: {len(rows_)} ({len(by_key)} kinds)")
        for k, n in by_key.most_common(a.top):
            out(f"  {n:6}  {k[:160]}")
        F.add(check, f"{len(rows_)} notes, {len(by_key)} kinds; most: " + ", ".join(f"{k[:60]} {n}" for k, n in by_key.most_common(3)),
              f"{R} --section gaps", count=len(rows_))
    if not any_gap:
        out("none")

    # --- outcome: what happened, for the brief --------------------------------------------------------------
    out("\n## Outcome (wars, civil wars, capitulations and peace; territory; the player; speed)")
    _, world = rec.load(path, "world")
    world = [r for r in world if r.get("tick", "").isdigit()]
    events_ = [r for r in notes if (r["system"] in ("war", "ai_war") and r["kind"] != "sent_home")
               or (r["system"] == "civil_war" and r["kind"] == "end")
               or (r["system"] == "diplomacy" and r["kind"] in ("war", "war_end", "annex", "faction_create", "subject"))]
    for r in events_[:25]:
        out(f"{r['date'][:10]}  {r['country']:4} {r['system']}/{r['kind']}: {N.text(r['text'])[:180]}")
    if len(events_) > 25:
        out(f"... {len(events_) - 25} more: {R} --section war,diplomacy")
    if not events_:
        out("no wars, civil wars or peace deals")
    gain, loss = Counter(), Counter()
    for r in control:
        gain[r["to"]] += 1
        loss[r["from"]] += 1
    if control:
        net = sorted(set(gain) | set(loss), key=lambda c: -(gain[c] - loss[c]))
        out("territory (provinces, net): gained " + ", ".join(f"{N.tag(c)} +{gain[c] - loss[c]}" for c in net[:5] if gain[c] > loss[c])
            + "; lost " + ", ".join(f"{N.tag(c)} {gain[c] - loss[c]}" for c in reversed(net[-5:]) if gain[c] < loss[c]))
    if world and player:
        mine = [r for r in world if r["tag"] == player]
        if mine:
            w0, w1 = mine[0], mine[-1]
            out(f"player {N.tag(player)}: civ {w0['num_of_civilian_factories']} -> {w1['num_of_civilian_factories']}, "
                f"mil {w0['num_of_military_factories']} -> {w1['num_of_military_factories']}, divisions {w0['num_divisions']} -> "
                f"{w1['num_divisions']}, states {w0['num_of_controlled_states']} -> {w1['num_of_controlled_states']}, "
                f"{w1['ideology']}{', faction ' + w1['faction'] if w1['faction'] else ''}{', at war with ' + w1['enemies'] if w1['enemies'] else ''}")
    if world:
        last_t = world[-1]["tick"]
        at_war = sorted({r["tag"] for r in world if r["tick"] == last_t and r["enemies"]})
        out(f"at war at the end: {', '.join(at_war) or 'nobody'}")
    if perf:
        sims_ = [float(r["sim_ms"] or 0) for r in perf]
        out(f"speed: {sum(sims_) / len(sims_):.0f} ms per game day on average, first month "
            f"{sum(sims_[:30]) / len(sims_[:30]):.0f}, last month {sum(sims_[-30:]) / len(sims_[-30:]):.0f}")

    # --- metrics: rates per game month, shares, values (compare.py) ---------------------------------------------
    nk = Counter((r["system"], r["kind"]) for r in notes if not only or r["country"] == only)
    for f_ in F.items:
        if f_["count"] > 1 or f_["check"] not in ("perf-growth",):
            M.rate("finding:" + f_["check"], f_["count"], CHECKS[f_["check"]][1])
    ai_att = [r for r in notes if r["system"] == "ai" and r["kind"] in ("attack", "attack_bold") and (not only or r["country"] == only)]
    M.rate("ai_attacks", len(ai_att), "AI attacks ordered")
    if ai:
        M.share("ai_attack_taken", sum(n for (k, res), n in outcome.items() if res == "target taken"),
                sum(n for (k, res), n in outcome.items() if res != "pending"), "AI attacks whose target was taken within 10 days")
        M.share("ai_attack_nothing", sum(n for (k, res), n in outcome.items() if res == "nothing in 10 days"),
                sum(n for (k, res), n in outcome.items() if res != "pending"), "AI attacks where nothing happened within 10 days")
    M.rate("ai_holds", nk[("ai", "hold")], "AI hold decisions")
    M.rate("ai_break_offs", nk[("ai", "break_off")], "AI attacks broken off")
    M.rate("retreats", sum(n for (s_, k), n in nk.items() if s_ == "combat" and k == "retreat"), "divisions retreating")
    M.rate("destroyed", sum(n for (s_, k), n in nk.items() if s_ == "combat" and k == "destroyed"), "divisions destroyed")
    M.rate("provinces_taken", len([r for r in control if not only or only in (r["to"], r["from"])]), "provinces changing hands")
    M.rate("battle_hours", len(battles), "battle-hours (one battle for one hour)")
    M.share("plans_off_line", len(plan_bad), sum(1 for rows in by_plan.values() if rows and (not only or rows[0]["owner"] == only)),
            "plans with divisions away from the line")
    M.rate("main_efforts", len(mains), "AI main effort changes")
    M.share("main_effort_no_route", len(noroute), len(mains), "AI main efforts with no route")
    M.share("offensive_reached", off_total["reached"], off_total["pick"], "AI offensives that reached their target")
    M.share("offensive_stale", off_total["stale"], off_total["pick"], "AI offensives given up as stale")
    M.rate("commands", len(cmds), "commands executed")
    busiest = sorted(activity_by, key=lambda t: -activity_by[t][0])[:8]  # the biggest armies, and the player's
    for tag_, (total_, shares, other_, mpd_) in activity_by.items():
        if tag_ in busiest or tag_ in (player, only):
            for g_, v_ in shares.items():
                M.share(f"activity:{tag_}:{g_}", v_, 1, f"{tag_}'s division-hours {g_} (last 90 days)")
    if perf:
        sims_ = [float(r["sim_ms"] or 0) for r in perf]
        M.value("ms_per_day", sum(sims_) / len(sims_), "simulation ms per game day, mean")
        M.value("ms_per_day_last_month", sum(sims_[-30:]) / len(sims_[-30:]), "simulation ms per game day, last 30 days")
        M.value("ms_per_day_per_1000_divisions", 1000 * sum(sims_) / max(1, sum(float(r["divisions"] or 0) for r in perf)),
                "simulation ms per game day per 1000 divisions")
        for k in systems:
            M.value(f"ms:{k}", sum(float(r.get(k) or 0) for r in perf) / len(perf), f"{k} ms per game day, mean")
    if world:
        lt = world[-1]["tick"]
        M.value("countries_at_war_end", len({r["tag"] for r in world if r["tick"] == lt and r["enemies"]}), "countries at war at the end")
    return out, F, M


def render(a, out, F, M, path):
    order = [s for s in out.sections if s[0] not in ("overview", "outcome")]
    if a.json:
        print(json.dumps({"recording": path, "overview": out.get("overview")[2], "outcome": out.get("outcome")[2],
                          "findings": F.sorted(), "metrics": {k: {"kind": kd, "value": v, "means": w} for k, (kd, v, w) in M.items.items()},
                          "game_months": M.months, "checks": {k: {"severity": s, "means": d} for k, (s, d) in CHECKS.items()},
                          "sections": {s[0]: {"title": s[1], "lines": s[2]} for s in order}}, indent=1))
        return
    for ln in out.get("overview")[2]:
        print(ln)
    if a.section:
        want = [w.strip().lower() for w in a.section.split(",") if w.strip()]
        picked = []
        for w in want:  # a slug as it is, else every section whose slug holds it
            exact = [s for s in out.sections if s[0] == w]
            picked += [s for s in (exact or [s for s in out.sections if w in s[0]]) if s not in picked]
        if not picked:
            print(f"\nno section matches {a.section!r}; there are: {', '.join(s[0] for s in out.sections)}")
        for s in picked:
            print(f"\n## {s[1]}")
            for ln in s[2]:
                print(ln)
        return
    print("\n## Outcome")
    for ln in out.get("outcome")[2]:
        print(ln)
    items = F.sorted()
    print(f"\n## Findings ({len(items)}, most severe first; checks are listed in report.py's CHECKS)")
    if not items:
        print("nothing flagged")
    for f in items:
        per = f" ({f['count'] / max(M.months, 1e-9):.2g}/month)" if f["count"] > 1 else ""
        print(f"[{f['severity']}] {f['check']}: {f['summary']}{per}")
        for e in f["examples"]:
            print(f"    - {e}")
        if f["drill"]:
            print(f"    -> {f['drill']}")
    print("\n## Sections (report.py REC --section SLUG[,SLUG] for one in full; --all for every one)")
    print(", ".join(f"{s[0]} ({len(s[2])})" for s in order))
    if a.all:
        for s in order:
            print(f"\n## {s[1]}")
            for ln in s[2]:
                print(ln)


if __name__ == "__main__":
    main()
