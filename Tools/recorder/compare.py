"""Two of our recordings side by side: did a change make things better? Runs report.py's analysis on both.

    python compare.py                  # the one before the newest -> the newest
    python compare.py OLD              # OLD -> the newest
    python compare.py OLD NEW [--country TAG] [--all] [--json] [--min 10]

Prints: the findings new in NEW, gone from it and changed in rate (per game month, so runs of different lengths
compare); the figures (report.py's Metrics) that moved by --min percent or more, marked better / worse where the
direction is known; and the outcome lines (wars, peace, annexations) only one run has. --all lists every figure.
A recording argument is a folder name or part of one, as for the other tools.
"""
import argparse
import json
import os
import re

import _engine  # noqa: F401  (engine tools on the path, Recordings/ as the root)
import rec
import report

# which way is better for a figure: -1 lower, +1 higher (findings and ms are lower-is-better by their prefix)
BETTER = {
    "ai_attack_taken": 1, "ai_attack_nothing": -1, "ai_break_offs": -1, "plans_off_line": -1, "main_effort_no_route": -1,
    "offensive_reached": 1, "offensive_stale": -1, "ms_per_day": -1, "ms_per_day_last_month": -1,
    "ms_per_day_per_1000_divisions": -1,
}


def better(name):
    if name.startswith(("finding:", "ms:")):
        return -1
    return BETTER.get(name, 0)


def fmt(kind, v):
    if v is None:
        return "-"
    if kind == "share":
        return f"{v:.0%}"
    if kind == "rate":
        return f"{v:,.0f}/mo" if abs(v) >= 1000 else f"{v:.3g}/mo"
    if isinstance(v, float):
        return f"{v:,.0f}" if abs(v) >= 1000 else f"{v:.3g}"
    return str(v)


def change(old, new):
    """Relative change in percent; None when either is missing, inf when old is 0."""
    if old is None or new is None:
        return None
    if old == 0:
        return 0.0 if new == 0 else float("inf")
    return 100 * (new - old) / abs(old)


def pick(args):
    dirs = rec._dirs(rec.root())
    if len(args) >= 2:
        return rec.find(args[0]), rec.find(args[1])
    if len(args) == 1:
        return rec.find(args[0]), rec.find(None)
    if len(dirs) < 2:
        raise SystemExit("compare needs two recordings")
    return os.path.join(rec.root(), dirs[-2]), os.path.join(rec.root(), dirs[-1])


def outcome_events(out):
    """The outcome's dated event lines without their date, for a set difference."""
    lines = (out.get("outcome") or [None, None, []])[2]
    return {re.sub(r"^\d{4}-\d\d-\d\d\s+", "", ln): ln for ln in lines if re.match(r"^\d{4}-\d\d-\d\d ", ln)}


def main():
    rec.setup_stdout()
    ap = argparse.ArgumentParser()
    ap.add_argument("recs", nargs="*")
    ap.add_argument("--country")
    ap.add_argument("--all", action="store_true", help="every figure, not only those that moved")
    ap.add_argument("--json", action="store_true")
    ap.add_argument("--min", type=float, default=10, help="percent a figure must move to be listed")
    a = ap.parse_args()
    old_path, new_path = pick(a.recs)
    if os.path.abspath(old_path) == os.path.abspath(new_path):
        raise SystemExit(f"both are {old_path}")
    runs = []
    for p in (old_path, new_path):
        out, F, M = report.analyse(p, a.country)
        runs.append((p, out, F, M, rec.meta(p)))
    (op, oo, oF, oM, om), (np_, no, nF, nM, nm) = runs

    ofind = {f["check"]: f for f in oF.items}
    nfind = {f["check"]: f for f in nF.items}
    rate = lambda f, M: f["count"] / max(M.months, 1e-9)
    new_f = [nfind[c] for c in nfind if c not in ofind]
    gone_f = [ofind[c] for c in ofind if c not in nfind]
    moved_f = []
    for c in nfind:
        if c in ofind and c != "perf-growth":  # one per run: its figures (ms_per_day...) carry the change
            r0, r1 = rate(ofind[c], oM), rate(nfind[c], nM)
            ch = change(r0, r1)
            if ch is not None and abs(ch) >= a.min:
                moved_f.append((c, r0, r1, ch))

    names = sorted(set(oM.items) | set(nM.items))
    figures = []
    for k in names:
        kind = (nM.items.get(k) or oM.items.get(k))[0]
        what = (nM.items.get(k) or oM.items.get(k))[2]
        v0 = oM.items[k][1] if k in oM.items else (0.0 if k.startswith("finding:") else None)
        v1 = nM.items[k][1] if k in nM.items else (0.0 if k.startswith("finding:") else None)
        ch = change(v0, v1)
        # too small to matter: a system's ms under half a millisecond, a share under 2 points
        small = v0 is not None and v1 is not None and (
            (k.startswith("ms:") and abs(v1 - v0) < 0.5) or (kind == "share" and abs(v1 - v0) < 0.02))
        moved = ch is not None and abs(ch) >= a.min and not small
        if a.all or (moved and not k.startswith("finding:")):  # findings have their own section
            d = better(k)
            verdict = "" if not moved or d == 0 or ch is None else ("better" if (ch > 0) == (d > 0) else "worse")
            figures.append({"name": k, "kind": kind, "old": v0, "new": v1, "change": ch, "verdict": verdict, "means": what})
    figures.sort(key=lambda f: (f["verdict"] == "", f["name"].startswith("ms:"), -abs(f["change"] or 0) if f["change"] != float("inf") else -1e9))

    oev, nev = outcome_events(oo), outcome_events(no)
    until = min(oM.end_date, nM.end_date)  # events past the shorter run's end aren't a difference
    only_old = [oev[k] for k in oev if k not in nev and oev[k][:10] <= until[:10]]
    only_new = [nev[k] for k in nev if k not in oev and nev[k][:10] <= until[:10]]

    if a.json:
        print(json.dumps({"old": op, "new": np_, "old_months": oM.months, "new_months": nM.months,
                          "findings_new": new_f, "findings_gone": gone_f,
                          "findings_moved": [{"check": c, "old_per_month": r0, "new_per_month": r1, "change": ch} for c, r0, r1, ch in moved_f],
                          "figures": [{**f, "change": None if f["change"] in (None, float("inf")) else f["change"],
                                       "from_zero": f["change"] == float("inf")} for f in figures],
                          "outcome_only_old": only_old, "outcome_only_new": only_new}, indent=1))
        return

    def head(p, m, M):
        return f"{os.path.basename(p)}: player {m.get('player') or '(none)'}, {M.items['game_days'][1]:.0f} game days ({M.months:.1f} months)"
    print(f"# compare (old -> new){' for ' + a.country if a.country else ''}")
    print("old " + head(op, om, oM))
    print("new " + head(np_, nm, nM))
    ratio = max(oM.months, nM.months) / max(min(oM.months, nM.months), 1e-9)
    if ratio >= 2:
        print(f"! the runs differ in length x{ratio:.1f}: rates are per month, but shares, values and 'last month' "
              f"figures come from different stages of the game")

    print("\n## Findings")
    if not (new_f or gone_f or moved_f):
        print("no finding came, went or moved by {:.0f}% or more".format(a.min))
    for f in sorted(new_f, key=lambda f: report.SEVERITY[f["severity"]]):
        print(f"new   [{f['severity']}] {f['check']}: {f['summary']} ({rate(f, nM):.2g}/month)")
        for e in f["examples"][:2]:
            print(f"        - {e}")
        if f["drill"]:
            print(f"        -> {f['drill']}")
    for f in gone_f:
        print(f"gone  [{f['severity']}] {f['check']}: was {f['summary']} ({rate(f, oM):.2g}/month)")
    for c, r0, r1, ch in sorted(moved_f, key=lambda x: -abs(x[3]) if x[3] != float("inf") else -1e9):
        print(f"{'fewer' if r1 < r0 else 'more ':5} [{nfind[c]['severity']}] {c}: {fmt('rate', r0)} -> {fmt('rate', r1)} "
              f"({'new' if ch == float('inf') else f'{ch:+.0f}%'}); now {nfind[c]['summary']}")
    same = [c for c in nfind if c in ofind and c not in {x[0] for x in moved_f}]
    if same:
        print(f"about the same: {', '.join(same)}")

    print(f"\n## Figures ({'all' if a.all else f'moved {a.min:.0f}% or more'}; better/worse where the direction is known)")
    if not figures:
        print("none moved")
    w = max([len(f["name"]) for f in figures] or [10])
    for f in figures:
        if f["kind"] == "share" and f["old"] is not None and f["new"] is not None:
            ch = f"{100 * (f['new'] - f['old']):+.0f}pt"  # a share moves in points
        else:
            ch = "new" if f["change"] == float("inf") else "-" if f["change"] is None else f"{f['change']:+.0f}%"
        print(f"{f['name']:{w}}  {fmt(f['kind'], f['old']):>10} -> {fmt(f['kind'], f['new']):>10}  {ch:>6}  {f['verdict']:6}  {f['means']}")

    print(f"\n## Outcome (events only one run has, up to {until[:10]})")
    if not only_old and not only_new:
        print("the same wars, peace deals and annexations")
    for ln in only_old[:12]:
        print(f"old only  {ln}")
    for ln in only_new[:12]:
        print(f"new only  {ln}")


if __name__ == "__main__":
    main()
