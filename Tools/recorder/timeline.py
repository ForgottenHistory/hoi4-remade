"""One country's, province's or plan's story in time order, across all files of a recording: "why did X happen".

    python timeline.py [REC] --tag ETH [--from 1936-02-01] [--to 1936-04-01] [--systems ai_country,plans/distribute]
    python timeline.py [REC] --province 977
    python timeline.py [REC] --plan 13
    options: --grep REGEX (only lines whose text matches), --all (bookkeeping notes too), --commands (a country's
             commands too), --no-fold, --limit N (lines, default 400)

--tag: the country's notes, territory it gained and lost, its government, faction and wars changing (world.tsv),
       its commands with --commands.
--province: control changes, battles there (one line a battle: first hour, length, bar), divisions arriving and
       leaving, notes about it (its province column, an @province in the text, an AI or plan target).
--plan: the plan's figures as they change (plans.tsv), its fronts, notes naming it, divisions joining and leaving.

The head counts what the window holds by system/kind, so you see what to narrow on. Repeats fold: a run of the
same system/kind whose text differs only in numbers becomes its first line with "x7 until <date>"; a different
text of that kind ends the run. Weekly bookkeeping notes (BOOKKEEPING) are left out unless --all.
"""
import argparse
import re
from collections import Counter

import _engine  # noqa: F401  (engine tools on the path, Recordings/ as the root)
import names
import rec

# weekly or per-hour bookkeeping: counted in the head, shown only with --all (a system alone means all its kinds)
BOOKKEEPING = {("politics", "week"), ("production", "week"), ("construction", "week"), ("equipment", "week"),
               ("equipment", "versions"), ("equipment", "losses"), ("deployment", "week"), ("ai_peace",),
               ("recording",), ("plans", "cost"), ("plans", "paths"), ("decision_ai", "cost"), ("ai", "pool"),
               ("manpower", "reinforce")}


def bookkeeping(system, kind):
    return (system,) in BOOKKEEPING or (system, kind) in BOOKKEEPING


def norm(text):
    return re.sub(r"\d+(\.\d+)?", "#", text)


def main():
    rec.setup_stdout()
    ap = argparse.ArgumentParser()
    ap.add_argument("rec", nargs="?")
    g = ap.add_mutually_exclusive_group(required=True)
    g.add_argument("--tag")
    g.add_argument("--province", type=int)
    g.add_argument("--plan", type=int)
    ap.add_argument("--from", dest="since", default="")
    ap.add_argument("--to", dest="until", default="")
    ap.add_argument("--systems", help="only these note systems or system/kind (comma-separated)")
    ap.add_argument("--grep", help="only lines whose text matches this regex")
    ap.add_argument("--all", action="store_true", help="bookkeeping notes too")
    ap.add_argument("--commands", action="store_true", help="with --tag: the country's commands too")
    ap.add_argument("--no-fold", action="store_true")
    ap.add_argument("--limit", type=int, default=400)
    a = ap.parse_args()
    path = rec.find(a.rec)
    N = names.Names(path)
    tag, prov, plan = a.tag, a.province, a.plan

    def in_window(date):
        return (not a.since or date[:len(a.since)] >= a.since) and (not a.until or date[:len(a.until)] <= a.until)

    want = None
    if a.systems:
        want = [w.strip().split("/") for w in a.systems.split(",") if w.strip()]
    pat = re.compile(a.grep) if a.grep else None

    events = []  # (tick, order, date, source, key, text)
    head = Counter()
    hidden = Counter()

    def add(t, order, date, source, key, text, fold=None):
        """FOLD: what must stay the same for the line to fold into the one before (default: the text without numbers)."""
        if not in_window(date):
            return
        if want is not None and source == "note" and not any(
                key[0] == w[0] and (len(w) == 1 or key[1] == w[1]) for w in want):
            return
        if want is not None and source != "note" and not any(w[0] == source for w in want):
            return
        head[f"{source}:{'/'.join(key)}" if source == "note" else source] += 1
        if source == "note" and not a.all and bookkeeping(*key):
            hidden["/".join(key)] += 1
            return
        if pat and not pat.search(text):
            return
        events.append((t, order, date, source, key, text, norm(text) if fold is None else fold))

    # --- notes ---------------------------------------------------------------------------------------------
    at = re.compile(rf"@{prov}(?!\d)") if prov else None
    plan_re = re.compile(rf"\bplan {plan}\b") if plan else None
    _, notes = rec.load(path, "notes")
    for r in notes:
        if not r.get("tick", "").isdigit():
            continue
        if tag and r["country"] != tag:
            continue
        if prov and not (r["province"] == str(prov) or at.search(r["text"])
                         or (r["target"] == str(prov) and r["system"] in ("ai", "plans", "ai_offensive"))):
            continue
        if plan and not plan_re.search(r["text"]):
            continue
        where = ""
        if not tag:
            where = f"{r['country']} "
        if r["province"] not in ("0", "") and not prov:
            where += f"at {N.prov(r['province'])} "
        if r["unit"] not in ("0", ""):
            where += f"unit {r['unit']} "
        add(int(r["tick"]), 1, r["date"], "note", (r["system"], r["kind"]), where + N.text(r["text"]))

    # --- control ---------------------------------------------------------------------------------------------
    _, control = rec.load(path, "control")
    for r in control:
        if not r.get("tick", "").isdigit():
            continue
        if tag and tag in (r["from"], r["to"]):
            verb = "takes" if r["to"] == tag else "loses"
            add(int(r["tick"]), 0, r["date"], "control", ("control",),
                f"{verb} {N.prov(r['province'])} ({r['from']} -> {r['to']}, owner {r['owner']})")
        elif prov and r["province"] == str(prov):
            add(int(r["tick"]), 0, r["date"], "control", ("control",), f"{N.tag(r['from'])} -> {N.tag(r['to'])} (owner {r['owner']})")

    # --- a country: world.tsv changes (government, faction, enemies), commands ------------------------------
    if tag:
        _, world = rec.load(path, "world")
        last = None
        for r in world:
            if r.get("tag") != tag or not r.get("tick", "").isdigit():
                continue
            cur = (r["ideology"], r["faction"], r["enemies"])
            if last is not None and cur != last:
                parts = []
                if cur[0] != last[0]:
                    parts.append(f"government {last[0]} -> {cur[0]}")
                if cur[1] != last[1]:
                    parts.append(f"faction '{last[1]}' -> '{cur[1]}'")
                if cur[2] != last[2]:
                    old, new = set(last[2].split()), set(cur[2].split())
                    if new - old:
                        parts.append("at war with +" + " +".join(sorted(new - old)))
                    if old - new:
                        parts.append("no longer at war with -" + " -".join(sorted(old - new)))
                add(int(r["tick"]), 0, r["date"], "world", ("world",), "; ".join(parts))
            last = cur
        _, countries = rec.load(path, "countries")
        cid = next((r["id"] for r in countries if r.get("tag") == tag), None)
        if a.commands and cid:
            cpat = re.compile(rf"\bCountryId={cid}\b")
            _, cmds = rec.load(path, "commands")
            for r in cmds:
                if r.get("tick", "").isdigit() and cpat.search(r["fields"]):
                    fields = re.sub(r"\s*(CountryId|Priority|CommandId)=\S+", "", r["fields"])
                    add(int(r["tick"]), 2, r["date"], "command", (r["command"],), f"{r['command']} {fields[:200]}")
        elif cid:
            _, cmds = rec.load(path, "commands")
            cpat = re.compile(rf"\bCountryId={cid}\b")
            n = sum(1 for r in cmds if r.get("tick", "").isdigit() and in_window(r["date"]) and cpat.search(r["fields"]))
            if n:
                hidden[f"commands (--commands)"] += n

    # --- a province: battles there, divisions coming and going ------------------------------------------------
    if prov:
        _, battles = rec.load(path, "battles")
        runs = {}
        def close(run):
            s, e, r0, r1 = run
            add(s, 0, r0["date"], "battle", ("battle",),
                f"from {N.prov(r0['from'])}: {e - s + 1}h until {r1['date']}, bar {r0['percent']}% -> {r1['percent']}%, "
                f"{len(rec.ids(r0['attackers']))} vs {len(rec.ids(r0['defenders']))} at the start, "
                f"{len(rec.ids(r1['attackers']))} vs {len(rec.ids(r1['defenders']))} at the end, {r0['terrain']}"
                + (f", river {r0['river']}" if r0.get("river") not in ("", "none", None) else ""))
        for r in battles:
            if r.get("to") != str(prov) or not r.get("tick", "").isdigit():
                continue
            t = int(r["tick"])
            run = runs.get(r["from"])
            if run and t - run[1] <= 1:
                run[1], run[3] = t, r
            else:
                if run:
                    close(run)
                runs[r["from"]] = [t, t, r, r]
        for run in runs.values():
            close(run)

    if prov or plan:
        _, divs = rec.load(path, "divisions")
        where, inplan = {}, {}
        for r in divs:
            if not r.get("tick", "").isdigit():
                continue
            uid, t = r["id"], int(r["tick"])
            if prov:
                was = where.get(uid)
                now = None if r["why"] == "gone" else r["province"]
                p = str(prov)
                if was != p and now == p:
                    add(t, 3, r["date"], "division", ("arrive",), f"{uid} {r['tag']} arrives from {N.prov(was) if was else '(new)'}, {r['state']}, plan {r['plan']}")
                elif was == p and now != p:
                    add(t, 3, r["date"], "division", ("leave",), f"{uid} {r['tag']} " + (f"leaves for {N.prov(now)}" if now else "is gone"))
                if now is None:
                    where.pop(uid, None)
                else:
                    where[uid] = now
            if plan:
                was = inplan.get(uid)
                now = r["plan"] if r["why"] != "gone" else None
                p = str(plan)
                if was != p and now == p:
                    add(t, 3, r["date"], "division", ("joins",), f"{uid} {r['tag']} joins at {N.prov(r['province'])} (slot {N.prov(r['slot'])})")
                elif was == p and now != p:
                    add(t, 3, r["date"], "division", ("leaves",), f"{uid} {r['tag']} " + ("is gone" if now is None else f"leaves for plan {now} at {N.prov(r['province'])}"))
                if now is None:
                    inplan.pop(uid, None)
                else:
                    inplan[uid] = now

    # --- a plan: its rows and fronts --------------------------------------------------------------------------
    if plan:
        _, plans = rec.load(path, "plans")
        for r in plans:
            if r.get("plan") == str(plan) and r.get("tick", "").isdigit():
                text = ("removed" if r["owner"] == "removed" else
                        f"{r['owner']} vs {r['country']}{' (AI)' if r['ai'] == '1' else ''} army {r['army']}: {r['divisions']} divisions, "
                        f"{r['slotted']} slotted, {r['holding']} holding, {r['marching']} marching, {r['away']} away, "
                        f"{r['unslotted']} unslotted, fronts {r['fronts']}")
                # holding/marching churn hourly: fold over it, not over the figures that tell (divisions, away, fronts)
                add(int(r["tick"]), 0, r["date"], "plan", ("plan",), text,
                    fold=(r["owner"], r["divisions"], r["slotted"], r["away"], r["unslotted"], r["fronts"]))
        _, fronts = rec.load(path, "plan_fronts")
        for r in fronts:
            if r.get("plan") == str(plan) and r.get("tick", "").isdigit():
                ps = rec.ids(r["provinces"])
                add(int(r["tick"]), 0, r["date"], "front", ("front",), fold=(r["front"], r["count"]), text=
                    f"front {r['front']}: {r['count']} provinces: " + ", ".join(N.prov(x) for x in ps[:6]) + (" ..." if len(ps) > 6 else ""))

    events.sort(key=lambda e: (e[0], e[1]))

    # --- fold runs of the same kind whose text differs only in numbers ----------------------------------------
    lines = []  # [tick, date, source, key, text, count, last date, fold key]
    open_ = {}  # (source, key) -> index in lines of its current run
    for t, _, date, source, key, text, fold in events:
        k = (source, key)
        i = open_.get(k)
        if not a.no_fold and i is not None and lines[i][7] == fold:
            lines[i][5] += 1
            lines[i][6] = date
            continue
        open_[k] = len(lines)
        lines.append([t, date, source, key, text, 1, date, fold])

    subject = f"country {N.tag(tag)}" if tag else f"province {N.prov(prov)}" if prov else f"plan {plan}"
    window = f", {a.since or 'start'} -> {a.until or 'end'}" if a.since or a.until else ""
    print(f"# {subject} in {path}{window}")
    print("holds: " + ", ".join(f"{k} {n}" for k, n in head.most_common(20)) + (f", ... {len(head) - 20} more kinds" if len(head) > 20 else ""))
    if hidden:
        print("left out: " + ", ".join(f"{k} {n}" for k, n in hidden.most_common()) + " (--all for the bookkeeping notes)")
    if not lines:
        print("nothing in this window")
        return
    for t, date, source, key, text, n, last, _ in lines[:a.limit]:
        label = "/".join(key) if source == "note" else source
        fold = f"  [x{n} until {last}]" if n > 1 else ""
        print(f"{date}  {label:22} {text[:400]}{fold}")
    if len(lines) > a.limit:
        print(f"... {len(lines) - a.limit} more lines: narrow with --from/--to, --systems or --grep, or raise --limit")


if __name__ == "__main__":
    main()
